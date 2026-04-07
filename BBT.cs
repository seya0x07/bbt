using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TradingPlatform.BusinessLayer;

namespace BBT
{
    public class BigTradesBubble : Indicator, IVolumeAnalysisIndicator
    {
        [InputParameter("Buy threshold", 0, 1, 1000000000, 1, 0)]
        public double BuyThreshold = 100;

        [InputParameter("Sell threshold", 1, 1, 1000000000, 1, 0)]
        public double SellThreshold = 100;

        [InputParameter("Keep bubbles", 2, 10, 5000, 1, 0)]
        public int MaxBubbles = 300;

        [InputParameter("Min bubble size (px)", 3, 8, 80, 1, 0)]
        public int MinBubbleSize = 40;

        [InputParameter("Max bubble size (px)", 4, 8, 160, 1, 0)]
        public int MaxBubbleSize = 80;

        [InputParameter("Bubble opacity", 5, 20, 255, 1, 0)]
        public int BubbleOpacity = 165;

        [InputParameter("Label font size", 6, 6, 24, 1, 0)]
        public int LabelFontSize = 9;

        [InputParameter("Price offset (ticks)", 7, 0, 50, 1, 0)]
        public int PriceOffsetTicks = 1;

        [InputParameter("Show label", 8)]
        public bool ShowLabel = true;

        [InputParameter("Buy color", 9)]
        public Color BuyColor = Color.LimeGreen;

        [InputParameter("Sell color", 10)]
        public Color SellColor = Color.IndianRed;

        [InputParameter("Unknown color", 11)]
        public Color UnknownColor = Color.DimGray;

        [InputParameter("Show sample bubble", 12)]
        public bool ShowSampleBubble = false;

        [InputParameter("Sample bubble size", 13, 1, 1000000000, 1, 0)]
        public double SampleBubbleSize = 250;

        [InputParameter("Max historical bubbles", 14, 10, 2000, 1, 0)]
        public int MaxHistoricalBubbles = 250;

        [InputParameter("Display mode", 15, variants: new object[]
        {
            "Bubbles",     RenderMode.Bubbles,
            "Dots",        RenderMode.Dots,
            "Price lines", RenderMode.PriceLines,
            "Text only",   RenderMode.TextOnly,
            "Power zones", RenderMode.PowerZones
        })]
        public RenderMode Display = RenderMode.Bubbles;

        [InputParameter("Dot size (px)", 16, 2, 24, 1, 0)]
        public int DotSize = 8;

        [InputParameter("Line length (px)", 17, 4, 120, 1, 0)]
        public int LineLength = 22;

        [InputParameter("Line width (px)", 18, 1, 8, 1, 0)]
        public int LineWidth = 2;

        [InputParameter("Max visible draw items", 19, 10, 1000, 1, 0)]
        public int MaxVisibleDrawItems = 150;

        [InputParameter("Zone volume threshold", 20, 1, 1000000000, 1, 0)]
        public double ZoneVolumeThreshold = 1000;

        [InputParameter("Zone trades threshold", 21, 0, 1000000, 1, 0)]
        public int ZoneTradesThreshold = 0;

        [InputParameter("Zone abs delta %", 22, 0, 100, 1, 0)]
        public double ZoneAbsDeltaPercent = 0;

        [InputParameter("Show hover info", 23)]
        public bool ShowHoverInfo = true;

        // ── bubble state ──────────────────────────────────────────────────────
        private readonly object bubblesLock = new object();
        private readonly List<BubblePrint> bubbles = new List<BubblePrint>();
        private readonly HashSet<string> seenBubbleKeys = new HashSet<string>(StringComparer.Ordinal);

        // ── history-load throttle ─────────────────────────────────────────────
        private static readonly TimeSpan HistoryReloadThrottle = TimeSpan.FromMilliseconds(500);
        private DateTime loadedFromTime     = DateTime.MinValue;
        private DateTime loadedToTime       = DateTime.MinValue;
        private DateTime lastHistoryLoadUtc = DateTime.MinValue;
        private bool historyLoadFailed;
        private volatile bool historyLoadInProgress;

        // ── cached GDI resources (recreated when settings change) ─────────────
        private Font         _font;
        private SolidBrush   _textBrush;
        private SolidBrush   _buyBrush, _sellBrush, _unknownBrush;
        private Pen          _outlinePen, _buyPen, _sellPen, _unknownPen;
        private StringFormat _textFormat;
        // power-zone GDI
        private SolidBrush   _pzBuyBrush, _pzSellBrush, _pzUnknownBrush;
        private Pen          _pzBuyPen, _pzSellPen, _pzUnknownPen;
        private Font         _pzFont;
        private SolidBrush   _pzTextBrush, _pzBackBrush;
        // settings snapshot for GDI rebuild detection
        private int   _cachedOpacity   = -1;
        private int   _cachedFontSize  = -1;
        private int   _cachedLineWidth = -1;
        private Color _cachedBuy, _cachedSell, _cachedUnknown;

        // ── reflection cache: type → (propertyName → PropertyInfo) ───────────
        private static readonly ConcurrentDictionary<Type, ConcurrentDictionary<string, PropertyInfo>>
            PropCache = new ConcurrentDictionary<Type, ConcurrentDictionary<string, PropertyInfo>>();

        // ── enum / type parse cache ───────────────────────────────────────────
        private static object _subscribeQuoteTypeCache;
        private static object _historyTypeCache;
        private static bool   _enumCacheInitialized;
        private static readonly object _enumCacheLock = new object();

        public BigTradesBubble()
        {
            this.Name        = "BBT";
            this.Description = "Big Trades Bubble — plots large trades on the chart as sized markers with live tape streaming and historical back-fill.";
            this.SeparateWindow = false;
            this.AllowFitAuto   = false;
            this.OnBackGround   = false;
        }

        public bool IsRequirePriceLevelsCalculation => false;

        public void VolumeAnalysisData_Loaded()
        {
            this.CurrentChart?.RedrawBuffer();
        }

        protected override void OnInit()
        {
            this.TrySubscribeToTrades();
            if (this.Symbol != null)
                this.Symbol.NewLast += this.OnSymbolNewLast;
        }

        protected override void OnClear()
        {
            if (this.Symbol != null)
                this.Symbol.NewLast -= this.OnSymbolNewLast;

            lock (this.bubblesLock)
            {
                this.bubbles.Clear();
                this.seenBubbleKeys.Clear();
            }

            this.loadedFromTime        = DateTime.MinValue;
            this.loadedToTime          = DateTime.MinValue;
            this.lastHistoryLoadUtc    = DateTime.MinValue;
            this.historyLoadFailed     = false;
            this.historyLoadInProgress = false;

            this.DisposeGdiResources();
        }

        protected override void OnUpdate(UpdateArgs args) { }

        // ─────────────────────────────────────────────────────────────────────
        //  PAINT
        // ─────────────────────────────────────────────────────────────────────
        public override void OnPaintChart(PaintChartEventArgs args)
        {
            base.OnPaintChart(args);

            if (this.Display == RenderMode.PowerZones)
            {
                this.DrawPowerZones(args);
                return;
            }

            this.TryScheduleHistoryLoad(args);

            var chart  = this.CurrentChart;
            var window = chart?.MainWindow;
            if (window == null) return;

            var converter = window.CoordinatesConverter;
            var rect      = window.ClientRectangle;

            this.TryGetVisibleTimeRange(args, out var visibleFromTime, out var visibleToTime);

            BubblePrint[] snapshot;
            lock (this.bubblesLock)
                snapshot = BuildSnapshot(this.bubbles, visibleFromTime, visibleToTime, this.MaxVisibleDrawItems);

            if (snapshot.Length == 0 && !this.ShowSampleBubble)
                return;

            this.EnsureGdiResources();

            foreach (var bubble in snapshot)
                this.DrawMarker(args, rect, converter, bubble);

            if (this.ShowSampleBubble && this.TryCreateSampleBubble(out var sampleBubble))
                this.DrawMarker(args, rect, converter, sampleBubble);

            if (this.ShowHoverInfo)
                this.DrawBubbleTooltip(args, rect, converter, snapshot);
        }

        private static BubblePrint[] BuildSnapshot(
            List<BubblePrint> source,
            DateTime fromTime, DateTime toTime,
            int maxItems)
        {
            var candidates = new List<BubblePrint>(Math.Min(source.Count, maxItems * 2));
            foreach (var b in source)
            {
                if (b.IsHistorical && (b.Time < fromTime || b.Time > toTime))
                    continue;
                candidates.Add(b);
            }

            if (candidates.Count > maxItems)
            {
                candidates.Sort((a, b) => b.Size.CompareTo(a.Size));
                candidates.RemoveRange(maxItems, candidates.Count - maxItems);
            }

            candidates.Sort((a, b) => a.Time.CompareTo(b.Time));
            return candidates.ToArray();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  LIVE TRADE HANDLER
        // ─────────────────────────────────────────────────────────────────────
        private void OnSymbolNewLast(Symbol symbol, Last last)
        {
            if (last == null) return;

            var side      = this.ResolveTradeSide(last.AggressorFlag);
            var threshold = this.GetThreshold(side);
            if (threshold <= 0 || last.Size < threshold) return;

            lock (this.bubblesLock)
            {
                this.AddBubbleNoLock(new BubblePrint
                {
                    TradeId      = this.TryGetStringProperty(last, "TradeId"),
                    Time         = this.ResolveTradeTime(last),
                    Price        = this.ApplyPriceOffset(last.Price, side),
                    Size         = last.Size,
                    Threshold    = threshold,
                    Side         = side,
                    Label        = this.FormatTradeSize(last.Size),
                    IsHistorical = false
                });
            }

            this.CurrentChart?.RedrawBuffer();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  HISTORY LOADING — background thread, never blocks paint
        // ─────────────────────────────────────────────────────────────────────
        private void TryScheduleHistoryLoad(PaintChartEventArgs args)
        {
            if (this.historyLoadInProgress) return;
            if (!this.TryGetVisibleTimeRange(args, out var fromTime, out var toTime)) return;
            if (!this.ShouldReloadHistory(fromTime, toTime)) return;

            this.historyLoadInProgress = true;
            this.lastHistoryLoadUtc    = DateTime.UtcNow;

            var padding     = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, (toTime - fromTime).Ticks / 5));
            var requestFrom = fromTime - padding;
            var requestTo   = toTime   + padding;

            Task.Run(() =>
            {
                try
                {
                    var history = this.TryGetTradeHistory(requestFrom, requestTo);
                    if (history == null) { this.historyLoadFailed = true; return; }

                    var historicalBubbles = this.ExtractBubblesFromHistory(history);
                    if (historicalBubbles.Count > this.MaxHistoricalBubbles)
                    {
                        historicalBubbles.Sort((a, b) => b.Size.CompareTo(a.Size));
                        if (historicalBubbles.Count > this.MaxHistoricalBubbles)
                            historicalBubbles.RemoveRange(this.MaxHistoricalBubbles,
                                historicalBubbles.Count - this.MaxHistoricalBubbles);
                        historicalBubbles.Sort((a, b) => a.Time.CompareTo(b.Time));
                    }

                    lock (this.bubblesLock)
                    {
                        this.RemoveHistoricalBubblesNoLock();
                        foreach (var bubble in historicalBubbles)
                            this.AddBubbleNoLock(bubble, false);
                    }

                    this.loadedFromTime    = requestFrom;
                    this.loadedToTime      = requestTo;
                    this.historyLoadFailed = false;
                    this.CurrentChart?.RedrawBuffer();
                }
                finally { this.historyLoadInProgress = false; }
            });
        }

        private bool ShouldReloadHistory(DateTime visibleFromTime, DateTime visibleToTime)
        {
            var nowUtc = DateTime.UtcNow;
            if (this.loadedFromTime == DateTime.MinValue || this.loadedToTime == DateTime.MinValue) return true;
            if (nowUtc - this.lastHistoryLoadUtc < HistoryReloadThrottle) return false;

            var currentSpan = this.loadedToTime - this.loadedFromTime;
            if (currentSpan <= TimeSpan.Zero) return true;

            var marginTicks = Math.Max(TimeSpan.FromSeconds(10).Ticks, currentSpan.Ticks / 5);
            var innerFrom   = this.loadedFromTime + TimeSpan.FromTicks(marginTicks);
            var innerTo     = this.loadedToTime   - TimeSpan.FromTicks(marginTicks);

            if (visibleFromTime >= innerFrom && visibleToTime <= innerTo) return false;
            if (this.historyLoadFailed && nowUtc - this.lastHistoryLoadUtc < TimeSpan.FromSeconds(2)) return false;

            return true;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  GDI RESOURCE CACHE
        // ─────────────────────────────────────────────────────────────────────
        private void EnsureGdiResources()
        {
            if (_cachedOpacity   == this.BubbleOpacity &&
                _cachedFontSize  == this.LabelFontSize  &&
                _cachedLineWidth == this.LineWidth       &&
                _cachedBuy       == this.BuyColor        &&
                _cachedSell      == this.SellColor       &&
                _cachedUnknown   == this.UnknownColor)
                return;

            this.DisposeGdiResources();

            _font         = new Font("Segoe UI", this.LabelFontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            _textBrush    = new SolidBrush(Color.White);
            _buyBrush     = new SolidBrush(this.GetBubbleColor(TradeSide.Buy));
            _sellBrush    = new SolidBrush(this.GetBubbleColor(TradeSide.Sell));
            _unknownBrush = new SolidBrush(this.GetBubbleColor(TradeSide.Unknown));
            _outlinePen   = new Pen(Color.FromArgb(225, Color.White), 1.25f);
            _buyPen       = new Pen(this.GetBubbleColor(TradeSide.Buy),     this.LineWidth);
            _sellPen      = new Pen(this.GetBubbleColor(TradeSide.Sell),    this.LineWidth);
            _unknownPen   = new Pen(this.GetBubbleColor(TradeSide.Unknown), this.LineWidth);
            _textFormat   = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            _pzBuyBrush     = new SolidBrush(Color.FromArgb(Math.Min(120, this.BubbleOpacity), this.BuyColor));
            _pzSellBrush    = new SolidBrush(Color.FromArgb(Math.Min(120, this.BubbleOpacity), this.SellColor));
            _pzUnknownBrush = new SolidBrush(Color.FromArgb(Math.Min(90,  this.BubbleOpacity), this.UnknownColor));
            _pzBuyPen       = new Pen(this.BuyColor,     1f);
            _pzSellPen      = new Pen(this.SellColor,    1f);
            _pzUnknownPen   = new Pen(this.UnknownColor, 1f);
            _pzFont         = new Font("Segoe UI", this.LabelFontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            _pzTextBrush    = new SolidBrush(Color.White);
            _pzBackBrush    = new SolidBrush(Color.FromArgb(180, 20, 24, 28));

            _cachedOpacity   = this.BubbleOpacity;
            _cachedFontSize  = this.LabelFontSize;
            _cachedLineWidth = this.LineWidth;
            _cachedBuy       = this.BuyColor;
            _cachedSell      = this.SellColor;
            _cachedUnknown   = this.UnknownColor;
        }

        private void DisposeGdiResources()
        {
            _font?.Dispose();         _font         = null;
            _textBrush?.Dispose();    _textBrush    = null;
            _buyBrush?.Dispose();     _buyBrush     = null;
            _sellBrush?.Dispose();    _sellBrush    = null;
            _unknownBrush?.Dispose(); _unknownBrush = null;
            _outlinePen?.Dispose();   _outlinePen   = null;
            _buyPen?.Dispose();       _buyPen       = null;
            _sellPen?.Dispose();      _sellPen      = null;
            _unknownPen?.Dispose();   _unknownPen   = null;
            _textFormat?.Dispose();   _textFormat   = null;

            _pzBuyBrush?.Dispose();     _pzBuyBrush     = null;
            _pzSellBrush?.Dispose();    _pzSellBrush    = null;
            _pzUnknownBrush?.Dispose(); _pzUnknownBrush = null;
            _pzBuyPen?.Dispose();       _pzBuyPen       = null;
            _pzSellPen?.Dispose();      _pzSellPen      = null;
            _pzUnknownPen?.Dispose();   _pzUnknownPen   = null;
            _pzFont?.Dispose();         _pzFont         = null;
            _pzTextBrush?.Dispose();    _pzTextBrush    = null;
            _pzBackBrush?.Dispose();    _pzBackBrush    = null;

            _cachedOpacity = -1;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  SUBSCRIBE / ENUM CACHE
        // ─────────────────────────────────────────────────────────────────────
        private void TrySubscribeToTrades()
        {
            if (this.Symbol == null) return;
            EnsureEnumCache();
            if (_subscribeQuoteTypeCache == null) return;
            var subscribeMethod = this.Symbol.GetType().GetMethod("Subscribe", BindingFlags.Instance | BindingFlags.Public);
            subscribeMethod?.Invoke(this.Symbol, new[] { _subscribeQuoteTypeCache });
        }

        private static void EnsureEnumCache()
        {
            if (_enumCacheInitialized) return;
            lock (_enumCacheLock)
            {
                if (_enumCacheInitialized) return;

                var sqType = Type.GetType("TradingPlatform.BusinessLayer.SubscribeQuoteType, TradingPlatform.BusinessLayer");
                if (sqType != null)
                    _subscribeQuoteTypeCache = TryParseEnum(sqType, "Trades") ?? TryParseEnum(sqType, "Last") ?? TryParseEnum(sqType, "Trade");

                var htType = Type.GetType("TradingPlatform.BusinessLayer.HistoryType, TradingPlatform.BusinessLayer");
                if (htType != null)
                    _historyTypeCache = TryParseEnum(htType, "Last") ?? TryParseEnum(htType, "Trade") ?? TryParseEnum(htType, "Trades");

                _enumCacheInitialized = true;
            }
        }

        private static object TryParseEnum(Type enumType, string name)
        {
            try   { return Enum.Parse(enumType, name, true); }
            catch { return null; }
        }

        private object TryParseEnumValue(string enumName)
        {
            var t = Type.GetType("TradingPlatform.BusinessLayer.SubscribeQuoteType, TradingPlatform.BusinessLayer");
            return t == null ? null : TryParseEnum(t, enumName);
        }

        private object TryParseHistoryType(string enumName)
        {
            var t = Type.GetType("TradingPlatform.BusinessLayer.HistoryType, TradingPlatform.BusinessLayer");
            return t == null ? null : TryParseEnum(t, enumName);
        }

        // ─────────────────────────────────────────────────────────────────────
        //  REFLECTION HELPERS
        // ─────────────────────────────────────────────────────────────────────
        private static PropertyInfo GetCachedProperty(object source, string propertyName)
        {
            if (source == null) return null;
            var type    = source.GetType();
            var typeMap = PropCache.GetOrAdd(type, _ => new ConcurrentDictionary<string, PropertyInfo>());
            return typeMap.GetOrAdd(propertyName, n => type.GetProperty(n, BindingFlags.Instance | BindingFlags.Public));
        }

        private object TryGetObjectProperty(object source, string propertyName)
            => GetCachedProperty(source, propertyName)?.GetValue(source);

        private double? TryGetDoubleProperty(object source, string propertyName)
        {
            var v = this.TryGetObjectProperty(source, propertyName);
            return v == null ? (double?)null : Convert.ToDouble(v, CultureInfo.InvariantCulture);
        }

        private DateTime? TryGetDateTimeProperty(object source, string propertyName)
        {
            var v = this.TryGetObjectProperty(source, propertyName);
            return v is DateTime dt ? dt : (DateTime?)null;
        }

        private string TryGetStringProperty(object source, string propertyName)
            => this.TryGetObjectProperty(source, propertyName)?.ToString();

        private TradeSide ResolveTradeSide(object aggressorFlag)
        {
            var text = aggressorFlag?.ToString() ?? string.Empty;
            if (text.IndexOf("buy",  StringComparison.OrdinalIgnoreCase) >= 0) return TradeSide.Buy;
            if (text.IndexOf("sell", StringComparison.OrdinalIgnoreCase) >= 0) return TradeSide.Sell;
            return TradeSide.Unknown;
        }

        private bool TryGetVisibleTimeRange(PaintChartEventArgs args, out DateTime fromTime, out DateTime toTime)
        {
            fromTime = DateTime.MinValue;
            toTime   = DateTime.MinValue;
            var window    = this.CurrentChart?.MainWindow;
            var converter = window?.CoordinatesConverter;
            if (window == null || converter == null) return false;
            var rect = window.ClientRectangle;
            fromTime = converter.GetTime(rect.Left);
            toTime   = converter.GetTime(rect.Right);
            if (toTime < fromTime) { var tmp = fromTime; fromTime = toTime; toTime = tmp; }
            return true;
        }

        private bool TryGetBarTime(int barIndex, out DateTime time)
        {
            time = DateTime.MinValue;
            var offset = (this.Count - 1) - barIndex;
            if (offset < 0) return false;
            try   { time = this.Time(offset); return time != default; }
            catch { return false; }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  HISTORY FETCH
        // ─────────────────────────────────────────────────────────────────────
        private object TryGetTradeHistory(DateTime fromTime, DateTime toTime)
        {
            if (this.Symbol == null) return null;
            EnsureEnumCache();
            var historyType = _historyTypeCache
                ?? this.TryParseHistoryType("Last")
                ?? this.TryParseHistoryType("Trade")
                ?? this.TryParseHistoryType("Trades");
            if (historyType == null) return null;

            var getTickHistoryMethod = this.Symbol.GetType()
                .GetMethod("GetTickHistory", new[] { historyType.GetType(), typeof(DateTime), typeof(DateTime) });
            if (getTickHistoryMethod != null)
            {
                try { return getTickHistoryMethod.Invoke(this.Symbol, new[] { historyType, fromTime, toTime }); }
                catch { }
            }

            var aggregationType = Type.GetType("TradingPlatform.BusinessLayer.HistoryAggregationTick, TradingPlatform.BusinessLayer");
            if (aggregationType == null) return null;
            try
            {
                var aggregation    = Activator.CreateInstance(aggregationType, historyType);
                var getHistoryMethod = this.Symbol.GetType()
                    .GetMethod("GetHistory", new[] { aggregationType, typeof(DateTime), typeof(DateTime) });
                return getHistoryMethod?.Invoke(this.Symbol, new[] { aggregation, fromTime, toTime });
            }
            catch { return null; }
        }

        private List<BubblePrint> ExtractBubblesFromHistory(object history)
        {
            var result = new List<BubblePrint>();
            if (history == null) return result;

            if (history is System.Collections.IEnumerable enumerable)
            {
                foreach (var item in enumerable)
                    this.TryAppendBubbleFromHistoryItem(item, result);
                if (result.Count > 0) return result;
            }

            var historyType   = history.GetType();
            var countProperty = historyType.GetProperty("Count",    BindingFlags.Instance | BindingFlags.Public);
            var getItemMethod = historyType.GetMethod("get_Item",    BindingFlags.Instance | BindingFlags.Public);
            if (countProperty == null || getItemMethod == null) return result;

            var count = Convert.ToInt32(countProperty.GetValue(history), CultureInfo.InvariantCulture);
            var seekOriginHistoryType = Type.GetType("TradingPlatform.BusinessLayer.SeekOriginHistory, TradingPlatform.BusinessLayer");
            var endOrigin = seekOriginHistoryType == null ? null : Enum.Parse(seekOriginHistoryType, "Begin", true);

            for (var i = 0; i < count; i++)
                this.TryAppendBubbleFromHistoryItem(getItemMethod.Invoke(history, new[] { (object)i, endOrigin }), result);

            return result;
        }

        private void TryAppendBubbleFromHistoryItem(object item, List<BubblePrint> target)
        {
            if (item == null) return;
            var price = this.TryGetDoubleProperty(item, "Price");
            var size  = this.TryGetDoubleProperty(item, "Size") ?? this.TryGetDoubleProperty(item, "Volume");
            if (!price.HasValue || !size.HasValue) return;

            var side      = this.ResolveTradeSide(this.TryGetObjectProperty(item, "AggressorFlag"));
            var threshold = this.GetThreshold(side);
            if (threshold <= 0 || size.Value < threshold) return;

            var time = this.ResolveTradeTime(item);
            if (time == default) return;

            target.Add(new BubblePrint
            {
                TradeId      = this.TryGetStringProperty(item, "TradeId"),
                Time         = time,
                Price        = this.ApplyPriceOffset(price.Value, side),
                Size         = size.Value,
                Threshold    = threshold,
                Side         = side,
                Label        = this.FormatTradeSize(size.Value),
                IsHistorical = true
            });
        }

        // ─────────────────────────────────────────────────────────────────────
        //  HELPERS
        // ─────────────────────────────────────────────────────────────────────
        private double GetThreshold(TradeSide side)
        {
            switch (side)
            {
                case TradeSide.Buy:  return this.BuyThreshold;
                case TradeSide.Sell: return this.SellThreshold;
                default:             return Math.Min(this.BuyThreshold, this.SellThreshold);
            }
        }

        private double ApplyPriceOffset(double price, TradeSide side)
        {
            var tickSize = this.Symbol?.GetTickSize(price) ?? 0;
            if (tickSize <= 0 || this.PriceOffsetTicks == 0) return price;
            switch (side)
            {
                case TradeSide.Buy:  return price + (tickSize * this.PriceOffsetTicks);
                case TradeSide.Sell: return price - (tickSize * this.PriceOffsetTicks);
                default:             return price;
            }
        }

        private DateTime ResolveTradeTime(object trade)
        {
            var candidateNames = new[] { "Time", "DateTime", "Timestamp", "LocalTime", "ServerTime", "TimeLeft" };
            foreach (var name in candidateNames)
            {
                var prop = GetCachedProperty(trade, name);
                if (prop?.PropertyType == typeof(DateTime))
                {
                    var value = (DateTime)prop.GetValue(trade);
                    if (value != default) return value;
                }
            }
            var symbolTime = this.TryGetDateTimeProperty(this.Symbol, "LastDateTime")
                          ?? this.TryGetDateTimeProperty(this.Symbol, "ServerTime");
            if (symbolTime.HasValue && symbolTime.Value != default) return symbolTime.Value;
            return DateTime.UtcNow;
        }

        private void AddBubbleNoLock(BubblePrint bubble, bool trimToMax = true)
        {
            var key = this.BuildBubbleKey(bubble);
            if (!this.seenBubbleKeys.Add(key)) return;
            this.bubbles.Add(bubble);
            if (!trimToMax) return;
            while (this.bubbles.Count > this.MaxBubbles)
            {
                var removed = this.bubbles[0];
                this.seenBubbleKeys.Remove(this.BuildBubbleKey(removed));
                this.bubbles.RemoveAt(0);
            }
        }

        private void RemoveHistoricalBubblesNoLock()
        {
            for (var i = this.bubbles.Count - 1; i >= 0; i--)
            {
                if (!this.bubbles[i].IsHistorical) continue;
                this.seenBubbleKeys.Remove(this.BuildBubbleKey(this.bubbles[i]));
                this.bubbles.RemoveAt(i);
            }
        }

        private string BuildBubbleKey(BubblePrint bubble)
        {
            if (!string.IsNullOrWhiteSpace(bubble.TradeId)) return bubble.TradeId;
            return string.Format(CultureInfo.InvariantCulture,
                "{0:O}|{1:F8}|{2:F2}|{3}", bubble.Time, bubble.Price, bubble.Size, bubble.Side);
        }

        private float GetBubbleDiameter(double size, double threshold)
        {
            var min = Math.Min(this.MinBubbleSize, this.MaxBubbleSize);
            var max = Math.Max(this.MinBubbleSize, this.MaxBubbleSize);
            if (threshold <= 0) return min;
            var ratio      = Math.Max(1d, size / threshold);
            var normalized = Math.Min(1d, (Math.Sqrt(ratio) - 1d) / 2d);
            return (float)(min + ((max - min) * normalized));
        }

        private Color GetBubbleColor(TradeSide side)
        {
            var baseColor = side == TradeSide.Buy ? this.BuyColor
                          : side == TradeSide.Sell ? this.SellColor
                          : this.UnknownColor;
            return Color.FromArgb(Math.Max(0, Math.Min(255, this.BubbleOpacity)), baseColor);
        }

        private string FormatTradeSize(double size)
        {
            if (size >= 1_000_000) return (size / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M";
            if (size >= 1_000)     return (size / 1_000d).ToString("0.#",     CultureInfo.InvariantCulture) + "K";
            return size.ToString("0", CultureInfo.InvariantCulture);
        }

        // ─────────────────────────────────────────────────────────────────────
        //  DRAW HELPERS
        // ─────────────────────────────────────────────────────────────────────
        private void DrawMarker(PaintChartEventArgs args, Rectangle rect, dynamic converter, BubblePrint bubble)
        {
            var x = (float)converter.GetChartX(bubble.Time);
            var y = (float)converter.GetChartY(bubble.Price);
            if (float.IsNaN(x) || float.IsNaN(y)) return;

            var fillBrush = bubble.Side == TradeSide.Buy  ? _buyBrush
                          : bubble.Side == TradeSide.Sell ? _sellBrush
                          : _unknownBrush;
            var linePen   = bubble.Side == TradeSide.Buy  ? _buyPen
                          : bubble.Side == TradeSide.Sell ? _sellPen
                          : _unknownPen;

            switch (this.Display)
            {
                case RenderMode.Dots:
                    this.DrawDot(args, rect, bubble, x, y, fillBrush, _outlinePen);
                    if (this.ShowLabel) this.DrawTextLabel(args, rect, bubble, x, y, _font, _textBrush);
                    return;
                case RenderMode.PriceLines:
                    this.DrawPriceLine(args, rect, bubble, x, y, linePen);
                    if (this.ShowLabel) this.DrawTextLabel(args, rect, bubble, x + this.LineLength + 6f, y, _font, _textBrush);
                    return;
                case RenderMode.TextOnly:
                    if (this.ShowLabel) this.DrawTextLabel(args, rect, bubble, x + 6f, y, _font, _textBrush);
                    return;
                default: break;
            }

            var diameter = this.GetBubbleDiameter(bubble.Size, bubble.Threshold);
            var radius   = diameter / 2f;
            var drawRect = new RectangleF(x - radius, y - radius, diameter, diameter);

            if (drawRect.Right < rect.Left || drawRect.Left > rect.Right ||
                drawRect.Bottom < rect.Top || drawRect.Top > rect.Bottom) return;

            args.Graphics.FillEllipse(fillBrush, drawRect);
            args.Graphics.DrawEllipse(_outlinePen, drawRect);
            if (this.ShowLabel)
                args.Graphics.DrawString(bubble.Label, _font, _textBrush, drawRect, _textFormat);
        }

        private void DrawBubbleTooltip(PaintChartEventArgs args, Rectangle rect, dynamic converter, BubblePrint[] snapshot)
        {
            var mouse = args.MousePosition;
            if (mouse.X < rect.Left || mouse.X > rect.Right || mouse.Y < rect.Top || mouse.Y > rect.Bottom) return;

            BubblePrint hovered  = null;
            double      bestDist = double.MaxValue;

            foreach (var bubble in snapshot)
            {
                var bx = (float)converter.GetChartX(bubble.Time);
                var by = (float)converter.GetChartY(bubble.Price);
                if (float.IsNaN(bx) || float.IsNaN(by)) continue;

                float hitRadius;
                switch (this.Display)
                {
                    case RenderMode.Dots:       hitRadius = Math.Max(2, this.DotSize / 2f) + 4f; break;
                    case RenderMode.PriceLines:
                    case RenderMode.TextOnly:   hitRadius = 8f; break;
                    default:                    hitRadius = this.GetBubbleDiameter(bubble.Size, bubble.Threshold) / 2f + 4f; break;
                }

                var dx   = mouse.X - bx;
                var dy   = mouse.Y - by;
                var dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist <= hitRadius && dist < bestDist) { bestDist = dist; hovered = bubble; }
            }

            if (hovered == null) return;

            var b        = hovered;
            var tickSize = this.Symbol?.GetTickSize(b.Price) ?? 0;
            var displayPrice = b.Price;
            if (tickSize > 0 && this.PriceOffsetTicks != 0)
                displayPrice = b.Side == TradeSide.Buy  ? b.Price - tickSize * this.PriceOffsetTicks
                             : b.Side == TradeSide.Sell ? b.Price + tickSize * this.PriceOffsetTicks
                             : b.Price;

            var priceStr = displayPrice.ToString("0.########", CultureInfo.InvariantCulture);
            var sideStr  = b.Side == TradeSide.Buy ? "BUY" : b.Side == TradeSide.Sell ? "SELL" : "?";
            var timeStr  = b.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var line1    = $"{sideStr}  {priceStr}";
            var line2    = $"{this.FormatTradeSize(b.Size)}  {timeStr}";

            var font = _pzFont ?? _font;
            if (font == null) return;

            var g    = args.Graphics;
            var sz1  = g.MeasureString(line1, font);
            var sz2  = g.MeasureString(line2, font);
            var boxW = Math.Max(sz1.Width, sz2.Width) + 14f;
            var boxH = sz1.Height + sz2.Height + 10f;

            var bxScreen = (float)converter.GetChartX(b.Time);
            var byScreen = (float)converter.GetChartY(b.Price);
            float tipX   = bxScreen - boxW / 2f;
            float tipY   = byScreen - boxH - 10f;
            if (tipY < rect.Top + 4)  tipY = byScreen + 14f;
            if (tipX < rect.Left + 4) tipX = rect.Left + 4f;
            if (tipX + boxW > rect.Right - 4) tipX = rect.Right - boxW - 4f;

            var box         = new RectangleF(tipX, tipY, boxW, boxH);
            var borderColor = b.Side == TradeSide.Buy  ? this.BuyColor
                            : b.Side == TradeSide.Sell ? this.SellColor
                            : this.UnknownColor;

            using (var back       = new SolidBrush(Color.FromArgb(210, 18, 22, 28)))
            using (var border     = new Pen(Color.FromArgb(200, borderColor), 1.5f))
            using (var labelBrush = new SolidBrush(borderColor))
            {
                g.FillRectangle(back, box);
                g.DrawRectangle(border, box.X, box.Y, box.Width, box.Height);
                g.DrawString(line1, font, labelBrush,                  tipX + 7f, tipY + 4f);
                g.DrawString(line2, font, _pzTextBrush ?? _textBrush,  tipX + 7f, tipY + 4f + sz1.Height);
            }
        }

        private void DrawDot(PaintChartEventArgs args, Rectangle rect, BubblePrint bubble, float x, float y, SolidBrush fillBrush, Pen outlinePen)
        {
            var diameter = (float)Math.Max(2, this.DotSize);
            var radius   = diameter / 2f;
            var drawRect = new RectangleF(x - radius, y - radius, diameter, diameter);
            if (drawRect.Right < rect.Left || drawRect.Left > rect.Right || drawRect.Bottom < rect.Top || drawRect.Top > rect.Bottom) return;
            args.Graphics.FillEllipse(fillBrush, drawRect);
            args.Graphics.DrawEllipse(outlinePen, drawRect);
        }

        private void DrawPriceLine(PaintChartEventArgs args, Rectangle rect, BubblePrint bubble, float x, float y, Pen linePen)
        {
            var half = this.LineLength / 2f;
            var x1   = x - half;
            var x2   = x + half;
            if (x2 < rect.Left || x1 > rect.Right || y < rect.Top || y > rect.Bottom) return;
            args.Graphics.DrawLine(linePen, x1, y, x2, y);
        }

        private void DrawTextLabel(PaintChartEventArgs args, Rectangle rect, BubblePrint bubble, float x, float y, Font font, SolidBrush textBrush)
        {
            if (x < rect.Left || x > rect.Right || y < rect.Top || y > rect.Bottom) return;
            args.Graphics.DrawString(bubble.Label, font, textBrush, x, y);
        }

        private bool TryCreateSampleBubble(out BubblePrint bubble)
        {
            bubble = null;
            if (this.Count <= 0) return false;
            if (!this.TryGetBarTime(this.Count - 1, out var time)) return false;
            var price = this.Close();
            if (price <= 0) return false;
            bubble = new BubblePrint
            {
                Time         = time,
                Price        = this.ApplyPriceOffset(price, TradeSide.Buy),
                Size         = Math.Max(this.SampleBubbleSize, Math.Max(this.BuyThreshold, 1)),
                Threshold    = Math.Max(this.BuyThreshold, 1),
                Side         = TradeSide.Buy,
                Label        = "DBG",
                IsHistorical = false
            };
            return true;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  POWER ZONES
        // ─────────────────────────────────────────────────────────────────────
        private void DrawPowerZones(PaintChartEventArgs args)
        {
            var chart  = this.CurrentChart;
            var window = chart?.MainWindow;
            if (window == null) return;
            if (!this.TryGetVisibleTimeRange(args, out var visibleFromTime, out var visibleToTime)) return;
            if (!this.IsVolumeAnalysisReady()) return;

            this.EnsureGdiResources();

            var rect      = window.ClientRectangle;
            var converter = window.CoordinatesConverter;
            var barWidth  = Math.Max(4, chart.BarsWidth);
            BarZone hoveredZone     = null;
            double  hoveredDistance = double.MaxValue;

            for (var offset = 0; offset < this.Count; offset++)
            {
                DateTime barTime;
                try   { barTime = this.Time(offset); }
                catch { continue; }

                if (barTime < visibleFromTime || barTime > visibleToTime) continue;
                if (!this.TryGetBarZone(offset, out var zone)) continue;

                var x    = (float)converter.GetChartX(barTime);
                var high = (float)converter.GetChartY(this.High(offset));
                var low  = (float)converter.GetChartY(this.Low(offset));
                if (float.IsNaN(x) || float.IsNaN(high) || float.IsNaN(low)) continue;

                var top      = Math.Min(high, low);
                var bottom   = Math.Max(high, low);
                var zoneRect = new RectangleF(x - (barWidth / 2f), top, barWidth, Math.Max(3f, bottom - top));

                if (zoneRect.Right < rect.Left || zoneRect.Left > rect.Right ||
                    zoneRect.Bottom < rect.Top || zoneRect.Top > rect.Bottom) continue;

                var fillBrush  = zone.DeltaPercent > 0 ? _pzBuyBrush  : zone.DeltaPercent < 0 ? _pzSellBrush  : _pzUnknownBrush;
                var outlinePen = zone.DeltaPercent > 0 ? _pzBuyPen     : zone.DeltaPercent < 0 ? _pzSellPen     : _pzUnknownPen;

                args.Graphics.FillRectangle(fillBrush, zoneRect);
                args.Graphics.DrawRectangle(outlinePen, zoneRect.X, zoneRect.Y, zoneRect.Width, zoneRect.Height);

                var mouseDx = Math.Abs(args.MousePosition.X - x);
                if (mouseDx < hoveredDistance) { hoveredDistance = mouseDx; hoveredZone = zone; }
            }

            if (this.ShowHoverInfo && hoveredZone != null && hoveredDistance <= Math.Max(8, barWidth))
                this.DrawZoneInfo(args, rect, hoveredZone, _pzFont, _pzTextBrush, _pzBackBrush);
        }

        private bool IsVolumeAnalysisReady()
            => this.HistoricalData != null
            && this.HistoricalData.VolumeAnalysisCalculationProgress != null
            && this.HistoricalData.VolumeAnalysisCalculationProgress.State == VolumeAnalysisCalculationState.Finished;

        private bool TryGetBarZone(int offset, out BarZone zone)
        {
            zone = null;
            if (!this.IsVolumeAnalysisReady()) return false;
            try
            {
                var item  = this.HistoricalData[offset];
                var total = item?.VolumeAnalysisData?.Total;
                if (total == null) return false;
                if (total.Volume       < this.ZoneVolumeThreshold)         return false;
                if (total.Trades       < this.ZoneTradesThreshold)         return false;
                if (Math.Abs(total.DeltaPercent) < this.ZoneAbsDeltaPercent) return false;
                zone = new BarZone { Time = this.Time(offset), Volume = total.Volume, Trades = total.Trades, DeltaPercent = total.DeltaPercent };
                return true;
            }
            catch { return false; }
        }

        private void DrawZoneInfo(PaintChartEventArgs args, Rectangle rect, BarZone zone, Font font, SolidBrush textBrush, SolidBrush backgroundBrush)
        {
            var text = string.Format(CultureInfo.InvariantCulture,
                "Vol {0} | Trades {1} | Delta {2:0.#}%",
                this.FormatTradeSize(zone.Volume),
                zone.Trades.ToString(CultureInfo.InvariantCulture),
                zone.DeltaPercent);
            var size = args.Graphics.MeasureString(text, font);
            var box  = new RectangleF(rect.Left + 8, rect.Top + 8, size.Width + 12, size.Height + 8);
            args.Graphics.FillRectangle(backgroundBrush, box);
            args.Graphics.DrawString(text, font, textBrush, box.Left + 6, box.Top + 4);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  DATA CLASSES / ENUMS
    // ─────────────────────────────────────────────────────────────────────────
    internal sealed class BubblePrint
    {
        public string    TradeId      { get; set; }
        public DateTime  Time         { get; set; }
        public double    Price        { get; set; }
        public double    Size         { get; set; }
        public double    Threshold    { get; set; }
        public TradeSide Side         { get; set; }
        public string    Label        { get; set; }
        public bool      IsHistorical { get; set; }
    }

    internal sealed class BarZone
    {
        public DateTime Time         { get; set; }
        public double   Volume       { get; set; }
        public int      Trades       { get; set; }
        public double   DeltaPercent { get; set; }
    }

    internal enum TradeSide  { Buy, Sell, Unknown }
    public   enum RenderMode { Bubbles, Dots, PriceLines, TextOnly, PowerZones }
}
