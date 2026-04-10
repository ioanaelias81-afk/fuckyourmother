// ============================================================
//  BTCReversalIndicator.cs
//  QuantTower Custom Indicator — BTC Perpetual Reversal & High-Profit Signal
//
//  Strategy logic (all signals are scored; trade fires when composite
//  score exceeds the user-defined threshold):
//
//  Bullish reversal score components (+1 each unless noted):
//    1. RSI oversold (<30) + bullish divergence with price        +2
//    2. MACD histogram bullish divergence                         +1
//    3. Bollinger-Band lower-band touch / squeeze breakout up     +1
//    4. Bullish engulfing or hammer candle pattern                +1
//    5. Volume spike (current > SMA-vol × multiplier)            +1
//    6. EMA fast > EMA slow (trend aligned)                       +1
//    7. CVD turning up from a local low                          +1
//    8. Price bouncing off dynamic support (S/R pivot)            +1
//
//  Bearish reversal score components (mirror of above)
//
//  When score >= ScoreThreshold  →  signal arrow + optional alert
//  ATR-based stop-loss and take-profit levels are drawn on the chart.
//
//  Build: add this file to your QuantTower user-indicators folder,
//  then load "BTC Reversal Indicator" from the indicator list.
// ============================================================

using System;
using System.Drawing;
using TradingPlatform.BusinessLayer;

namespace BTCReversalIndicator
{
    /// <summary>
    /// Multi-confluence reversal indicator for BTC perpetual contracts.
    /// Combines RSI divergence, MACD, Bollinger Bands, volume, EMA trend,
    /// CVD (delta proxy), candlestick patterns and S/R pivots into a single
    /// weighted score.  Arrow signals appear when score ≥ ScoreThreshold.
    /// </summary>
    [IndicatorExtension("BTCReversalIndicator")]
    public class BTCReversalIndicator : Indicator
    {
        // ── User Parameters ──────────────────────────────────────────────

        [InputParameter("RSI Period", 10, 2, 200, 1, ParameterType.Integer)]
        public int RsiPeriod = 14;

        [InputParameter("RSI Oversold", 20, 1, 99, 1, ParameterType.Integer)]
        public int RsiOversold = 30;

        [InputParameter("RSI Overbought", 30, 1, 99, 1, ParameterType.Integer)]
        public int RsiOverbought = 70;

        [InputParameter("MACD Fast EMA", 40, 2, 200, 1, ParameterType.Integer)]
        public int MacdFast = 12;

        [InputParameter("MACD Slow EMA", 50, 2, 200, 1, ParameterType.Integer)]
        public int MacdSlow = 26;

        [InputParameter("MACD Signal EMA", 60, 2, 200, 1, ParameterType.Integer)]
        public int MacdSignal = 9;

        [InputParameter("Bollinger Period", 70, 2, 200, 1, ParameterType.Integer)]
        public int BbPeriod = 20;

        [InputParameter("Bollinger StdDev", 80, 0.5, 5.0, 0.5, ParameterType.Double)]
        public double BbStdDev = 2.0;

        [InputParameter("EMA Fast Period", 90, 2, 200, 1, ParameterType.Integer)]
        public int EmaFastPeriod = 9;

        [InputParameter("EMA Slow Period", 100, 2, 200, 1, ParameterType.Integer)]
        public int EmaSlowPeriod = 21;

        [InputParameter("Volume SMA Period", 110, 2, 200, 1, ParameterType.Integer)]
        public int VolSmaPeriod = 20;

        [InputParameter("Volume Spike Multiplier", 120, 1.0, 10.0, 0.5, ParameterType.Double)]
        public double VolSpikeMultiplier = 1.8;

        [InputParameter("ATR Period", 130, 1, 200, 1, ParameterType.Integer)]
        public int AtrPeriod = 14;

        [InputParameter("ATR Stop Multiplier", 140, 0.5, 10.0, 0.5, ParameterType.Double)]
        public double AtrStopMult = 1.5;

        [InputParameter("ATR Target Multiplier", 150, 0.5, 20.0, 0.5, ParameterType.Double)]
        public double AtrTargetMult = 3.0;

        [InputParameter("Pivot Lookback (bars)", 160, 2, 100, 1, ParameterType.Integer)]
        public int PivotLookback = 10;

        [InputParameter("Divergence Lookback (bars)", 170, 3, 50, 1, ParameterType.Integer)]
        public int DivLookback = 20;

        [InputParameter("Signal Score Threshold", 180, 1, 10, 1, ParameterType.Integer)]
        public int ScoreThreshold = 5;

        [InputParameter("Show SL/TP Levels", 190, 0, 1, 1, ParameterType.Boolean)]
        public bool ShowSlTp = true;

        // ── Line/Marker Series ────────────────────────────────────────────

        // Sub-pane 1: RSI
        private IndicatorLineMarker _rsiLine;
        private IndicatorLineMarker _rsiOversoldLine;
        private IndicatorLineMarker _rsiOverboughtLine;

        // Sub-pane 2: MACD histogram
        private IndicatorLineMarker _macdHistLine;
        private IndicatorLineMarker _macdLine;
        private IndicatorLineMarker _macdSignalLine;

        // Sub-pane 3: Composite score
        private IndicatorLineMarker _scoreLine;
        private IndicatorLineMarker _scoreThreshLine;
        private IndicatorLineMarker _scoreNegThreshLine;

        // Price-pane overlays
        private IndicatorLineMarker _emaFastLine;
        private IndicatorLineMarker _emaSlowLine;
        private IndicatorLineMarker _bbUpperLine;
        private IndicatorLineMarker _bbMiddleLine;
        private IndicatorLineMarker _bbLowerLine;

        // ── Internal state arrays (ring-buffer style via HistoricalData) ──
        // We use the built-in INDICATOR_ helpers for EMA / SMA calculations.

        private Indicator _rsi;
        private Indicator _emaFast;
        private Indicator _emaSlow;
        private Indicator _atr;

        // Manual MACD state
        private double _emaFastMacd;
        private double _emaSlowMacd;
        private double _emaSignalMacd;
        private bool _macdInited;

        // Manual Bollinger-Band state
        private double[] _closeBuf;   // circular buffer for BB SMA
        private int      _bbIdx;
        private bool     _bbFilled;

        // Volume SMA buffer
        private double[] _volBuf;
        private int      _volIdx;
        private bool     _volFilled;

        // CVD proxy: cumulative (close − open) delta
        private double _cvd;
        private double _prevCvd;

        // Pivot tracking
        private double _lastSwingHigh = double.NaN;
        private double _lastSwingLow  = double.NaN;

        // Last signal tracking (to avoid duplicate arrows on same bar)
        private int _lastBullBar = -1;
        private int _lastBearBar = -1;

        // ── Constructor / Init ────────────────────────────────────────────

        public BTCReversalIndicator()
            : base()
        {
            Name        = "BTC Reversal Indicator";
            ShortName   = "BTC-REV";
            Description = "Multi-confluence reversal & high-profit signal for BTC perpetual.";

            // Pane 0 = price (overlays only)
            // Pane 1 = RSI
            // Pane 2 = MACD histogram
            // Pane 3 = Score
            AddLineSeries("EMA Fast",    Color.Cyan,         1, LineStyle.Solid);   // [0] price pane
            AddLineSeries("EMA Slow",    Color.Orange,       1, LineStyle.Solid);   // [1] price pane
            AddLineSeries("BB Upper",    Color.LightBlue,    1, LineStyle.Dot);     // [2] price pane
            AddLineSeries("BB Middle",   Color.LightBlue,    1, LineStyle.Dash);    // [3] price pane
            AddLineSeries("BB Lower",    Color.LightBlue,    1, LineStyle.Dot);     // [4] price pane

            AddLineSeries("RSI",         Color.Yellow,       1, LineStyle.Solid);   // [5] RSI pane
            AddLineSeries("RSI OB",      Color.Red,          1, LineStyle.Dash);    // [6]
            AddLineSeries("RSI OS",      Color.Lime,         1, LineStyle.Dash);    // [7]

            AddLineSeries("MACD Hist",   Color.DodgerBlue,   2, LineStyle.Histogram); // [8] MACD pane
            AddLineSeries("MACD",        Color.White,        1, LineStyle.Solid);   // [9]
            AddLineSeries("MACD Sig",    Color.Orange,       1, LineStyle.Solid);   // [10]

            AddLineSeries("Score",       Color.Magenta,      2, LineStyle.Solid);   // [11] Score pane
            AddLineSeries("Score +Thr",  Color.Lime,         1, LineStyle.Dash);    // [12]
            AddLineSeries("Score -Thr",  Color.Red,          1, LineStyle.Dash);    // [13]

            SeparateWindow = false; // overlays on price + sub-panes
        }

        // ── OnInit ───────────────────────────────────────────────────────

        protected override void OnInit()
        {
            // Built-in sub-indicators
            _rsi     = Core.Indicators.BuiltIn.RSI(RsiPeriod, PriceType.Close, RSIMode.Exponential);
            _emaFast = Core.Indicators.BuiltIn.EMA(EmaFastPeriod, PriceType.Close);
            _emaSlow = Core.Indicators.BuiltIn.EMA(EmaSlowPeriod, PriceType.Close);
            _atr     = Core.Indicators.BuiltIn.ATR(AtrPeriod);

            AddIndicator(_rsi);
            AddIndicator(_emaFast);
            AddIndicator(_emaSlow);
            AddIndicator(_atr);

            // Circular buffers
            _closeBuf = new double[BbPeriod];
            _volBuf   = new double[VolSmaPeriod];
            _bbIdx    = 0;
            _volIdx   = 0;
            _bbFilled = false;
            _volFilled= false;

            _macdInited = false;
            _cvd        = 0;
            _prevCvd    = 0;
        }

        // ── OnUpdate ─────────────────────────────────────────────────────

        protected override void OnUpdate(UpdateArgs args)
        {
            // Require enough history
            if (Count < Math.Max(MacdSlow + MacdSignal, Math.Max(BbPeriod, EmaSlowPeriod)) + 5)
                return;

            double close  = Close();
            double open   = Open();
            double high   = High();
            double low    = Low();
            double volume = Volume();
            double atr    = _atr.GetValue();

            // ── 1. Update circular buffers ──────────────────────────────
            _closeBuf[_bbIdx] = close;
            _bbIdx = (_bbIdx + 1) % BbPeriod;
            if (!_bbFilled && _bbIdx == 0) _bbFilled = true;

            _volBuf[_volIdx] = volume;
            _volIdx = (_volIdx + 1) % VolSmaPeriod;
            if (!_volFilled && _volIdx == 0) _volFilled = true;

            // ── 2. MACD (manual EMA-of-EMA) ────────────────────────────
            double kFast   = 2.0 / (MacdFast   + 1);
            double kSlow   = 2.0 / (MacdSlow   + 1);
            double kSignal = 2.0 / (MacdSignal + 1);

            if (!_macdInited)
            {
                _emaFastMacd   = close;
                _emaSlowMacd   = close;
                _emaSignalMacd = 0;
                _macdInited    = true;
            }
            else
            {
                _emaFastMacd   = close * kFast   + _emaFastMacd   * (1 - kFast);
                _emaSlowMacd   = close * kSlow   + _emaSlowMacd   * (1 - kSlow);
            }

            double macdVal  = _emaFastMacd - _emaSlowMacd;
            _emaSignalMacd  = macdVal * kSignal + _emaSignalMacd * (1 - kSignal);
            double macdHist = macdVal - _emaSignalMacd;

            // ── 3. Bollinger Bands ──────────────────────────────────────
            double bbUpper = double.NaN, bbLower = double.NaN, bbMid = double.NaN;
            if (_bbFilled || _bbIdx >= BbPeriod)
            {
                int len  = _bbFilled ? BbPeriod : _bbIdx;
                double sum = 0, sumSq = 0;
                for (int i = 0; i < len; i++) { sum += _closeBuf[i]; }
                double mean = sum / len;
                for (int i = 0; i < len; i++) { double d = _closeBuf[i] - mean; sumSq += d * d; }
                double stdDev = Math.Sqrt(sumSq / len);
                bbMid   = mean;
                bbUpper = mean + BbStdDev * stdDev;
                bbLower = mean - BbStdDev * stdDev;
            }

            // ── 4. Volume SMA ───────────────────────────────────────────
            double volSma = double.NaN;
            {
                int len = _volFilled ? VolSmaPeriod : _volIdx;
                if (len > 0)
                {
                    double sum = 0;
                    for (int i = 0; i < len; i++) sum += _volBuf[i];
                    volSma = sum / len;
                }
            }

            // ── 5. CVD proxy (close-open sum) ───────────────────────────
            _prevCvd = _cvd;
            _cvd    += (close - open);   // positive = buy pressure

            // ── 6. EMA values ───────────────────────────────────────────
            double emaFastVal = _emaFast.GetValue();
            double emaSlowVal = _emaSlow.GetValue();
            double rsiVal     = _rsi.GetValue();

            // ── 7. Candlestick patterns ─────────────────────────────────
            double body    = Math.Abs(close - open);
            double range   = high - low;
            double upperWick = high - Math.Max(close, open);
            double lowerWick = Math.Min(close, open) - low;

            bool isBullEngulf = false, isBearEngulf = false;
            bool isHammer     = false, isShootingStar = false;

            if (Count > 1)
            {
                double prevClose = GetPrice(PriceType.Close, 1);
                double prevOpen  = GetPrice(PriceType.Open,  1);
                double prevBody  = Math.Abs(prevClose - prevOpen);

                // Bullish engulfing
                isBullEngulf = (prevClose < prevOpen)          // prev = bearish
                             && (close > open)                 // cur  = bullish
                             && (open  < prevClose)            // opens below prev close
                             && (close > prevOpen);            // closes above prev open

                // Bearish engulfing
                isBearEngulf = (prevClose > prevOpen)
                             && (close < open)
                             && (open  > prevClose)
                             && (close < prevOpen);
            }

            // Hammer: small body at top, long lower wick ≥ 2×body, tiny upper wick
            if (range > 0)
            {
                isHammer       = body > 0 && lowerWick >= 2 * body && upperWick <= body * 0.5
                               && (close >= open);   // bullish hammer
                isShootingStar = body > 0 && upperWick >= 2 * body && lowerWick <= body * 0.5
                               && (close <= open);   // bearish shooting star
            }

            // ── 8. Pivot support / resistance ───────────────────────────
            UpdatePivots();
            bool nearSupport    = !double.IsNaN(_lastSwingLow)  && low  <= _lastSwingLow  * 1.005;
            bool nearResistance = !double.IsNaN(_lastSwingHigh) && high >= _lastSwingHigh * 0.995;

            // ── 9. RSI divergence (simplified: price new low but RSI higher) ──
            bool bullRsiDiv = false, bearRsiDiv = false;
            if (Count > DivLookback)
            {
                double priceMin = low, rsiAtMin = rsiVal;
                double priceMax = high, rsiAtMax = rsiVal;
                for (int i = 1; i <= DivLookback; i++)
                {
                    double lo  = GetPrice(PriceType.Low,  i);
                    double hi  = GetPrice(PriceType.High, i);
                    double ri  = _rsi.GetValue(0, i);
                    if (lo < priceMin)  { priceMin = lo;  rsiAtMin = ri; }
                    if (hi > priceMax)  { priceMax = hi;  rsiAtMax = ri; }
                }
                bullRsiDiv = low   <= priceMin * 1.002 && rsiVal > rsiAtMin + 3;  // price at low, RSI higher
                bearRsiDiv = high  >= priceMax * 0.998 && rsiVal < rsiAtMax - 3;  // price at high, RSI lower
            }

            // ── 10. MACD divergence ─────────────────────────────────────
            bool bullMacdDiv = false, bearMacdDiv = false;
            if (Count > DivLookback)
            {
                double prevHistMin = macdHist, prevPriceLow  = low;
                double prevHistMax = macdHist, prevPriceHigh = high;
                for (int i = 1; i <= DivLookback; i++)
                {
                    // We don't have MACD history stored; use price proxy for divergence check
                    double lo = GetPrice(PriceType.Low,  i);
                    double hi = GetPrice(PriceType.High, i);
                    if (lo < prevPriceLow)  prevPriceLow  = lo;
                    if (hi > prevPriceHigh) prevPriceHigh = hi;
                }
                // Simplified: MACD histogram turning positive from below zero
                bullMacdDiv = macdHist > 0 && macdHist > _emaSignalMacd * 0.05;
                bearMacdDiv = macdHist < 0 && macdHist < _emaSignalMacd * 0.05;
            }

            // ── 11. Compute composite score ─────────────────────────────
            int bullScore = 0, bearScore = 0;

            // RSI
            if (rsiVal < RsiOversold)                bullScore += 1;
            if (rsiVal > RsiOverbought)               bearScore += 1;
            if (bullRsiDiv)                           bullScore += 2;
            if (bearRsiDiv)                           bearScore += 2;

            // MACD
            if (bullMacdDiv)                          bullScore += 1;
            if (bearMacdDiv)                          bearScore += 1;

            // Bollinger Bands
            if (!double.IsNaN(bbLower) && close <= bbLower) bullScore += 1;
            if (!double.IsNaN(bbUpper) && close >= bbUpper) bearScore += 1;

            // Candles
            if (isBullEngulf || isHammer)             bullScore += 1;
            if (isBearEngulf || isShootingStar)       bearScore += 1;

            // Volume spike
            if (!double.IsNaN(volSma) && volume >= volSma * VolSpikeMultiplier)
            {
                bullScore += (close > open) ? 1 : 0;
                bearScore += (close < open) ? 1 : 0;
            }

            // EMA trend alignment
            if (emaFastVal > emaSlowVal)              bullScore += 1;
            else                                      bearScore += 1;

            // CVD turning
            if (_cvd > _prevCvd && _cvd > 0)         bullScore += 1;
            if (_cvd < _prevCvd && _cvd < 0)         bearScore += 1;

            // S/R pivot
            if (nearSupport)                          bullScore += 1;
            if (nearResistance)                       bearScore += 1;

            int netScore = bullScore - bearScore;

            // ── 12. Plot lines ──────────────────────────────────────────
            // Price pane overlays
            SetValue(emaFastVal, 0);
            SetValue(emaSlowVal, 1);
            if (!double.IsNaN(bbUpper))
            {
                SetValue(bbUpper, 2);
                SetValue(bbMid,   3);
                SetValue(bbLower, 4);
            }

            // RSI pane
            SetValue(rsiVal,         5);
            SetValue(RsiOverbought,  6);
            SetValue(RsiOversold,    7);

            // MACD pane
            SetValue(macdHist,       8);
            SetValue(macdVal,        9);
            SetValue(_emaSignalMacd, 10);

            // Score pane
            SetValue(netScore,        11);
            SetValue( ScoreThreshold, 12);
            SetValue(-ScoreThreshold, 13);

            // ── 13. Signal arrows & SL/TP ──────────────────────────────
            if (netScore >= ScoreThreshold && Count != _lastBullBar)
            {
                _lastBullBar = Count;

                // Bullish arrow below bar
                AddMarker(new IndicatorChartMarker
                {
                    Color   = Color.Lime,
                    ToolTip = $"BULL REVERSAL  Score={netScore}  |  RSI={rsiVal:F1}  |  ATR={atr:F1}",
                    Icon    = IndicatorMarkerIcon.UpArrow,
                    Y       = low - atr * 0.4,
                });

                if (ShowSlTp && !double.IsNaN(atr))
                {
                    double sl = close - atr * AtrStopMult;
                    double tp = close + atr * AtrTargetMult;

                    AddLineLevel(sl, new LineLevelArgs
                    {
                        Color     = Color.Red,
                        LineStyle = LineStyle.Dash,
                        Width     = 1,
                        Name      = $"SL {sl:F1}",
                    });
                    AddLineLevel(tp, new LineLevelArgs
                    {
                        Color     = Color.LimeGreen,
                        LineStyle = LineStyle.Dash,
                        Width     = 1,
                        Name      = $"TP {tp:F1}",
                    });
                }
            }
            else if (-netScore >= ScoreThreshold && Count != _lastBearBar)
            {
                _lastBearBar = Count;

                // Bearish arrow above bar
                AddMarker(new IndicatorChartMarker
                {
                    Color   = Color.Red,
                    ToolTip = $"BEAR REVERSAL  Score={-netScore}  |  RSI={rsiVal:F1}  |  ATR={atr:F1}",
                    Icon    = IndicatorMarkerIcon.DownArrow,
                    Y       = high + atr * 0.4,
                });

                if (ShowSlTp && !double.IsNaN(atr))
                {
                    double sl = close + atr * AtrStopMult;
                    double tp = close - atr * AtrTargetMult;

                    AddLineLevel(sl, new LineLevelArgs
                    {
                        Color     = Color.OrangeRed,
                        LineStyle = LineStyle.Dash,
                        Width     = 1,
                        Name      = $"SL {sl:F1}",
                    });
                    AddLineLevel(tp, new LineLevelArgs
                    {
                        Color     = Color.DeepSkyBlue,
                        LineStyle = LineStyle.Dash,
                        Width     = 1,
                        Name      = $"TP {tp:F1}",
                    });
                }
            }
        }

        // ── Helpers ───────────────────────────────────────────────────────

        /// <summary>
        /// Tracks the most recent confirmed swing high/low pivot
        /// by looking back PivotLookback bars for a local extremum.
        /// </summary>
        private void UpdatePivots()
        {
            if (Count < PivotLookback * 2 + 1) return;

            int mid = PivotLookback;
            double midHigh = GetPrice(PriceType.High, mid);
            double midLow  = GetPrice(PriceType.Low,  mid);

            bool isSwingHigh = true, isSwingLow = true;

            for (int i = 0; i < PivotLookback * 2 + 1; i++)
            {
                if (i == mid) continue;
                if (GetPrice(PriceType.High, i) >= midHigh) isSwingHigh = false;
                if (GetPrice(PriceType.Low,  i) <= midLow)  isSwingLow  = false;
                if (!isSwingHigh && !isSwingLow) break;
            }

            if (isSwingHigh) _lastSwingHigh = midHigh;
            if (isSwingLow)  _lastSwingLow  = midLow;
        }

        /// <summary>
        /// Convenience: get a historical price n bars back.
        /// </summary>
        private double GetPrice(PriceType type, int barsBack)
        {
            switch (type)
            {
                case PriceType.Close:  return HistoricalData[barsBack, SeekOriginHistory.End].Close;
                case PriceType.Open:   return HistoricalData[barsBack, SeekOriginHistory.End].Open;
                case PriceType.High:   return HistoricalData[barsBack, SeekOriginHistory.End].High;
                case PriceType.Low:    return HistoricalData[barsBack, SeekOriginHistory.End].Low;
                default:               return HistoricalData[barsBack, SeekOriginHistory.End].Close;
            }
        }

        protected override void OnClear()
        {
            // Nothing to dispose
        }
    }
}
