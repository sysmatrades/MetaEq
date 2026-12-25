/*
 * Orb.Core - Opening Range Breakout with trend-conditioned direction
 * ----------------------------------------------------------------
 * Pure strategy logic, free of cAlgo/cTrader references so it can be unit
 * tested and so the adapter stays a thin translation layer.
 *
 * This is a faithful port of python/orb_tick_bt.py. The two are meant to agree;
 * divergence between them is a bug in one of them, which is the entire point of
 * having both plus the MQL5 original.
 *
 * SEMANTICS
 *  - range is the high/low of M1 bars in [sessionStart, sessionStart + range)
 *  - BUY STOP rests at rangeHigh + buffer, SELL STOP at rangeLow - buffer
 *  - each stop sits at the OPPOSITE edge of the range, so risk = range + buffer
 *  - optional take profit at R multiples of that risk
 *  - first breakout wins; the opposite pending order is cancelled
 *  - everything flattened at session end
 *
 * TREND FILTER (trendDays > 0)
 * Direction is no longer hardcoded. The trailing `trendDays` trading-day return
 * picks the side each day: above +threshold -> longs only, below -threshold ->
 * shorts only, inside the dead band -> no trade that day.
 *
 * LOOK-AHEAD, and it is easy to get wrong
 * Both operands must be COMPLETED days. Using today's final bar as "current"
 * would peek at a close that is not knowable when the range forms at 10:00, and
 * it inflates every result. cur = yesterday's close, ref = the close
 * trendDays trading days before that. A bug of exactly this shape cost a full
 * verification cycle in the Python engine.
 *
 * Time convention: every DateTime handed in is ALREADY broker wall clock.
 */

using System;
using System.Collections.Generic;

namespace Orb.Core
{
    public enum OrbPhase
    {
        Idle = 0,
        BuildingRange = 1,
        Armed = 2,
        InTrade = 3,
        Closed = 4,
        NoTrade = 5          // trend filter says stand aside today
    }

    public readonly struct OpeningRange
    {
        public readonly DateTime Day;
        public readonly double High;
        public readonly double Low;
        public readonly int BarCount;

        public OpeningRange(DateTime day, double high, double low, int barCount)
        {
            Day = day; High = high; Low = low; BarCount = barCount;
        }

        public bool IsValid => BarCount > 0 && High > Low;
    }

    public enum OrbIntent
    {
        None = 0,
        Arm = 1,
        Flatten = 2
    }

    public sealed class OrbStrategy
    {
        // ---- configuration -------------------------------------------------
        public TimeSpan SessionStart { get; set; } = new TimeSpan(10, 0, 0);
        public TimeSpan SessionEnd { get; set; } = new TimeSpan(16, 0, 0);
        public int RangeMinutes { get; set; } = 60;

        public bool TradeLongs { get; set; } = true;
        public bool TradeShorts { get; set; } = true;

        /// <summary>Entry sits this many pips beyond the range edge.</summary>
        public double BufferPips { get; set; } = 0.0;

        public bool UseTakeProfit { get; set; } = false;
        public double RrTarget { get; set; } = 1.0;

        public int TrendDays { get; set; } = 0;
        public double TrendThresholdPct { get; set; } = 0.0;

        public double PipSize { get; set; } = 0.01;   // GBPJPY: point 0.001, pip 0.01

        // ---- state ---------------------------------------------------------
        public OrbPhase Phase { get; private set; } = OrbPhase.Idle;
        public OpeningRange? Range { get; private set; }
        public bool TradedToday { get; private set; }
        public bool SkipToday { get; private set; }
        public string LastTrendNote { get; private set; } = "";

        private DateTime _day;
        private double _hi, _lo, _lastClose;
        private int _bars;
        private readonly List<double> _closes = new List<double>();

        public OrbStrategy()
        {
            _day = DateTime.MinValue;
            _hi = double.MinValue;
            _lo = double.MaxValue;
        }

        public TimeSpan RangeEnd => SessionStart + TimeSpan.FromMinutes(RangeMinutes);

        // BUFFER IS IN POINTS, NOT PIPS.
        //
        // The parameter is named BufferPips but is deliberately multiplied by
        // PointSize, not PipSize, to match python/orb_tick_bt.py, which does
        // buffer_pips * SYMBOL["point"]. PointSize is the price width of one
        // Python "point", and the adapter sets it from Symbol.TickSize: 0.001
        // on GBPJPY (digits 3), 0.1 on NAS100 (digits 1).
        //
        // Using PipSize here originally made this bot apply a buffer TEN TIMES
        // larger than the Python engine that selected the configuration -
        // verified on 2018-01-04: Python entered 152.421 (0.2 pip offset) where
        // this bot entered 152.438 (1.9 pips) from an identical range high of
        // 152.419.
        //
        // The sweep, the calibration and every reported result are in Python's
        // units. Align to them rather than the other way round.
        public double PointSize { get; set; } = 0.001;

        private double Buffer => BufferPips * PointSize;

        public bool AllowLong => TradeLongs && TrendAllowsLong;
        public bool AllowShort => TradeShorts && TrendAllowsShort;
        public bool TrendAllowsLong { get; private set; } = true;
        public bool TrendAllowsShort { get; private set; } = true;

        /// <summary>
        /// Side permitted today by the trend filter. With TrendDays == 0, or
        /// before enough history exists, the filter is inert and both configured
        /// sides are permitted - matching the Python engine exactly.
        /// </summary>
        private void ApplyTrend()
        {
            TrendAllowsLong = TradeLongs;
            TrendAllowsShort = TradeShorts;
            LastTrendNote = "off";
            if (TrendDays <= 0 || _closes.Count < TrendDays + 1)
            {
                LastTrendNote = "warmup";
                return;
            }
            double cur = _closes[_closes.Count - 1];
            double refP = _closes[_closes.Count - 1 - TrendDays];
            if (refP <= 0) { LastTrendNote = "no-ref"; return; }
            double chg = (cur - refP) / refP * 100.0;
            LastTrendNote = string.Format("{0:+0.00;-0.00;0.00}%", chg);
            if (chg > TrendThresholdPct) { TrendAllowsLong = TradeLongs; TrendAllowsShort = false; }
            else if (chg < -TrendThresholdPct) { TrendAllowsLong = false; TrendAllowsShort = TradeShorts; }
            else { TrendAllowsLong = false; TrendAllowsShort = false; }
        }

        // ---- tick-driven day/close bookkeeping (adapter-only path) ---------
        // The adapter builds the range from raw ticks and never calls OnBar, so the
        // bar-path rollover above never runs. The trend filter still needs the
        // trailing daily closes; python/orb_tick_bt.py defines a day's close as the
        // LAST POSITIVE BID TICK of the broker day (_day_close), and drops a day
        // entirely when its range window had no ticks. These two methods reproduce
        // that bookkeeping and nothing else.
        public int CloseCount => _closes.Count;

        // ---- persistence across restarts (live) ----------------------------
        public DateTime CurrentDay { get { return _day; } }
        public double LastCloseValue { get { return _lastClose; } }

        public List<double> ClosesSnapshot(int max)
        {
            int n = Math.Min(max, _closes.Count);
            return _closes.GetRange(_closes.Count - n, n);
        }

        public void RestoreState(DateTime day, double lastClose, IEnumerable<double> closes)
        {
            _day = day;
            _lastClose = lastClose;
            _closes.Clear();
            if (closes != null) _closes.AddRange(closes);
            if (_day != DateTime.MinValue) ApplyTrend();
        }

        public void NoteLastBid(double bid)
        {
            if (bid > 0) _lastClose = bid;
        }

        public bool RollDay(DateTime local, bool priorDayEvaluated)
        {
            var day = local.Date;
            if (day == _day) return false;
            if (priorDayEvaluated && _lastClose > 0) _closes.Add(_lastClose);
            _day = day;
            ApplyTrend();
            return true;
        }

        public OrbIntent OnBar(DateTime local, double high, double low, double close)
        {
            var day = local.Date;
            if (day != _day)
            {
                if (_lastClose > 0) _closes.Add(_lastClose);
                StartNewDay(day);
                ApplyTrend();
            }
            _lastClose = close;

            if (SessionEnd > SessionStart && local.TimeOfDay >= SessionEnd)
            {
                Phase = OrbPhase.Closed;
                return OrbIntent.Flatten;
            }
            if (local.TimeOfDay < SessionStart)
            {
                Phase = OrbPhase.Idle;
                return OrbIntent.None;
            }
            if (local.TimeOfDay < RangeEnd)
            {
                Phase = OrbPhase.BuildingRange;
                _hi = Math.Max(_hi, high);
                _lo = Math.Min(_lo, low);
                _bars++;
                return OrbIntent.None;
            }

            if (Phase == OrbPhase.BuildingRange || Phase == OrbPhase.Idle)
            {
                var r = new OpeningRange(_day, _hi, _lo, _bars);
                Range = r.IsValid ? (OpeningRange?)r : null;
                if (!r.IsValid) { Phase = OrbPhase.Closed; return OrbIntent.None; }

                if (!AllowLong && !AllowShort)
                {
                    // trend filter says stand aside
                    SkipToday = true;
                    Phase = OrbPhase.NoTrade;
                    return OrbIntent.None;
                }
                SkipToday = false;
                Phase = OrbPhase.Armed;
                return OrbIntent.Arm;
            }
            return OrbIntent.None;
        }

        public double EntryPrice(bool isLong)
        {
            if (!Range.HasValue) throw new InvalidOperationException("No range yet.");
            return isLong ? Range.Value.High + Buffer : Range.Value.Low - Buffer;
        }

        public double StopPrice(bool isLong)
        {
            if (!Range.HasValue) throw new InvalidOperationException("No range yet.");
            return isLong ? Range.Value.Low : Range.Value.High;
        }

        public double TakeProfitPrice(bool isLong)
        {
            if (!Range.HasValue) throw new InvalidOperationException("No range yet.");
            if (!UseTakeProfit) return 0.0;
            double risk = Math.Abs(EntryPrice(isLong) - StopPrice(isLong));
            return isLong ? EntryPrice(true) + risk * RrTarget
                          : EntryPrice(false) - risk * RrTarget;
        }

        public double RiskPerUnit(bool isLong) =>
            Math.Abs(EntryPrice(isLong) - StopPrice(isLong));

        private void StartNewDay(DateTime day)
        {
            _day = day;
            _hi = double.MinValue;
            _lo = double.MaxValue;
            _bars = 0;
            TradedToday = false;
            SkipToday = false;
            Range = null;
            Phase = OrbPhase.Idle;
        }
    }
}


namespace cAlgo.Robots
{

    //+------------------------------------------------------------------+
    //|                                        MultiSymbolCryptoEdge.cs  |
    //| Converted from MQL5 EA - cAlgo cBot (Pepperstone edition)        |
    //+------------------------------------------------------------------+

    // =====================================================================
    // Port of IntradayVolatilityBreakout.mq5 v1.00 (RobustifyTrading).
    // Exact-logic port (see v2 port notes for the platform-gap list):
    // - No take profit anywhere (MQL5 passes tp=0); SL only.
    // - Reverse_Mode fades breakouts (upper -> short, lower -> long).
    // - Regime periods are inputs (defaults 1 / 5); periods < 1 fail
    //   startup, mirroring INVALID_HANDLE -> INIT_FAILED.
    // - Confirmation_Timeframe is a TimeFrame input (any TF, like the
    //   MQL5 ENUM_TIMEFRAMES input); string default per cTrader pattern.
    // - No spread filter, no RR ratio, no 2dp lot rounding in v1.
    // - Entry blocking on ANY same-symbol position, flag-on-fill with
    //   unset-on-attach-failure, full-history Wilder ATR, unguarded
    //   degenerate arithmetic (MT5-exact, see previous version notes).
    // Unavoidable gaps: SYMBOL_LAST -> mid price; deviation/FOK -> n/a.
    // =====================================================================
    public enum IvbRegimeMode
    {
        LowVolatility,
        HighVolatility
    }

    public enum IvbTradeDirection
    {
        Both,
        LongOnly,
        ShortOnly
    }

    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class PortfolioBot : Robot
    {
        // =====================================================================
        // PORTFOLIO GUARD
        // =====================================================================
        [Parameter("Enable Portfolio Guard", Group = "Portfolio Guard", DefaultValue = false)]
        public bool EnablePortfolioGuard { get; set; }

        [Parameter("Enable CryptoEdge A Strategy", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnableCryptoEdgeAStrategy { get; set; }

        [Parameter("Enable CryptoEdge B Strategy", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnableCryptoEdgeBStrategy { get; set; }

        [Parameter("Enable IVB Strategy", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnableIvbStrategy { get; set; }

        [Parameter("Enable ORB Strategy", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnableOrbStrategy { get; set; }

        [Parameter("Enable Trend Pullback A Strategy", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnablePullbackStrategy { get; set; }

        [Parameter("Enable Trend Pullback B Strategy", Group = "Portfolio Guard", DefaultValue = false)]
        public bool EnablePullbackBStrategy { get; set; }

        [Parameter("Enable Breakout A Strategy (long only)", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnableBreakoutAStrategy { get; set; }

        [Parameter("Enable Breakout B Strategy (gold)", Group = "Portfolio Guard", DefaultValue = false)]
        public bool EnableBreakoutBStrategy { get; set; }

        [Parameter("Enable Gotobi Strategy", Group = "Portfolio Guard", DefaultValue = true)]
        public bool EnableGotobiStrategy { get; set; }

        [Parameter("Enable NAS100 Monday Strategy", Group = "Portfolio Guard", DefaultValue = false)]
        public bool EnableMondayStrategy { get; set; }

        // Disabled by default (2026-10-19): the strategy's equity drawdown on

        [Parameter("Max Combined Open Positions (0=off)", Group = "Portfolio Guard", DefaultValue = 3)]
        public int MaxCombinedPositions { get; set; }

        [Parameter("Max Portfolio Daily Loss USD (0=off)", Group = "Portfolio Guard", DefaultValue = 0.0)]
        public double MaxPortfolioDailyLossUsd { get; set; }

        [Parameter("Flatten All On Guard Trip", Group = "Portfolio Guard", DefaultValue = false)]
        public bool FlattenOnPortfolioGuardTrip { get; set; }

        // =====================================================================
        // CRYPTOEDGE STRATEGY - PARAMETERS
        // Two independent engines (A and B): each runs its own symbols with its
        // own timeframe and risk settings, under its own order label. They never
        // see each other's positions.
        // =====================================================================
        // ---- CryptoEdge A ----
        [Parameter("Trade Symbols (| separated, or ALL / CURRENT)", Group = "CryptoEdge A",
                   DefaultValue = "BTCUSD|XAUUSD|USDJPY")]
        public string CryptoSymbolsA { get; set; }


        [Parameter("Crypto Timeframe (all crypto symbols use this)", Group = "CryptoEdge A", DefaultValue = "Hour4")]
        public TimeFrame CryptoTimeframeA { get; set; }


        [Parameter("EMA Length", Group = "CryptoEdge A", DefaultValue = 200, MinValue = 1)]
        public int EmaLengthA { get; set; }


        [Parameter("Breakout Bars", Group = "CryptoEdge A", DefaultValue = 3, MinValue = 1)]
        public int BreakoutBarsA { get; set; }


        [Parameter("Stop Loss Bars", Group = "CryptoEdge A", DefaultValue = 5, MinValue = 1)]
        public int StopLossBarsA { get; set; }


        [Parameter("Risk Per Trade (%)", Group = "CryptoEdge A", DefaultValue = 1.0, MinValue = 0.01)]
        public double RiskPerTradeA { get; set; }


        [Parameter("Allow Multiple Positions", Group = "CryptoEdge A", DefaultValue = true)]
        public bool AllowMultiplePositionsA { get; set; }


        [Parameter("Max Positions", Group = "CryptoEdge A", DefaultValue = 5, MinValue = 1)]
        public int MaxPositionsA { get; set; }

        // ---- CryptoEdge A: profit lock ----
        // Once a position's floating profit (account currency, net of commission and
        // swap) reaches the trigger amount, its peak profit is tracked. If the profit
        // later falls back by more than the give-back percentage of that peak, the
        // position is closed at market. Off by default.
        [Parameter("Enable Profit Lock", Group = "CryptoEdge A", DefaultValue = false)]
        public bool ProfitLockEnabledA { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "CryptoEdge A", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerA { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "CryptoEdge A", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackA { get; set; }

        // ---- CryptoEdge B ----
        [Parameter("Trade Symbols (| separated, or ALL / CURRENT)", Group = "CryptoEdge B",
                   DefaultValue = "")]
        public string CryptoSymbolsB { get; set; }


        [Parameter("Crypto Timeframe (all crypto symbols use this)", Group = "CryptoEdge B", DefaultValue = "Hour4")]
        public TimeFrame CryptoTimeframeB { get; set; }


        [Parameter("EMA Length", Group = "CryptoEdge B", DefaultValue = 200, MinValue = 1)]
        public int EmaLengthB { get; set; }


        [Parameter("Breakout Bars", Group = "CryptoEdge B", DefaultValue = 3, MinValue = 1)]
        public int BreakoutBarsB { get; set; }


        [Parameter("Stop Loss Bars", Group = "CryptoEdge B", DefaultValue = 5, MinValue = 1)]
        public int StopLossBarsB { get; set; }


        [Parameter("Risk Per Trade (%)", Group = "CryptoEdge B", DefaultValue = 1.0, MinValue = 0.01)]
        public double RiskPerTradeB { get; set; }


        [Parameter("Allow Multiple Positions", Group = "CryptoEdge B", DefaultValue = true)]
        public bool AllowMultiplePositionsB { get; set; }


        [Parameter("Max Positions", Group = "CryptoEdge B", DefaultValue = 5, MinValue = 1)]
        public int MaxPositionsB { get; set; }

        // ---- CryptoEdge B: profit lock ----
        // Once a position's floating profit (account currency, net of commission and
        // swap) reaches the trigger amount, its peak profit is tracked. If the profit
        // later falls back by more than the give-back percentage of that peak, the
        // position is closed at market. Off by default.
        [Parameter("Enable Profit Lock", Group = "CryptoEdge B", DefaultValue = false)]
        public bool ProfitLockEnabledB { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "CryptoEdge B", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerB { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "CryptoEdge B", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackB { get; set; }

        // =====================================================================
        // STRATEGY DIVIDER (visual separator in the cTrader UI - no function)
        // =====================================================================
        [Parameter("IVB STRATEGY parameters below", Group = "======== STRATEGY DIVIDER ========", DefaultValue = "")]
        public string StrategyDividerB { get; set; }

        // =====================================================================
        // IVB STRATEGY - PARAMETERS
        // =====================================================================
        // -----------------------------------------------------------------
        // Breakout Parameters
        // -----------------------------------------------------------------
        [Parameter("ATR Period (Daily)", Group = "Breakout Parameters", DefaultValue = 5)]
        public int IvbAtrPeriod { get; set; }


        [Parameter("ATR Multiplier for Breakout Levels", Group = "Breakout Parameters", DefaultValue = 0.25)]
        public double AtrMultiplier { get; set; }


        [Parameter("ATR Multiplier for Stop Loss", Group = "Breakout Parameters", DefaultValue = 0.25)]
        public double StopAtrMultiplier { get; set; }


        [Parameter("Require Candle Close Confirmation", Group = "Breakout Parameters", DefaultValue = true)]
        public bool UseCandleClose { get; set; }


        [Parameter("Confirmation Timeframe", Group = "Breakout Parameters", DefaultValue = "Minute15")]
        public TimeFrame ConfirmationTimeframe { get; set; }


        // -----------------------------------------------------------------
        // Regime Filter
        // -----------------------------------------------------------------
        [Parameter("Short-Term ATR Period (Daily)", Group = "Regime Filter", DefaultValue = 1)]
        public int AtrShortPeriod { get; set; }


        [Parameter("Long-Term ATR Period (Daily)", Group = "Regime Filter", DefaultValue = 5)]
        public int AtrLongPeriod { get; set; }


        [Parameter("Regime Factor", Group = "Regime Filter", DefaultValue = 1.0)]
        public double AtrRegimeFactor { get; set; }


        [Parameter("Regime Filter Mode", Group = "Regime Filter", DefaultValue = IvbRegimeMode.LowVolatility)]
        public IvbRegimeMode RegimeFilterMode { get; set; }


        // -----------------------------------------------------------------
        // Trade Direction
        // -----------------------------------------------------------------
        [Parameter("Allowed Trade Direction", Group = "Trade Direction", DefaultValue = IvbTradeDirection.Both)]
        public IvbTradeDirection TradeDirection { get; set; }


        [Parameter("Reverse Mode (Fade Breakout)", Group = "Trade Direction", DefaultValue = false)]
        public bool ReverseMode { get; set; }


        // -----------------------------------------------------------------
        // Position Management
        // -----------------------------------------------------------------
        [Parameter("Fixed Risk Amount (Account Currency)", Group = "Position Management", DefaultValue = 500.0)]
        public double FixedRiskAmount { get; set; }


        [Parameter("Max Profit Per Trade (Account Currency, 0=off)", Group = "Position Management", DefaultValue = 0.0)]
        public double MaxProfitAmount { get; set; }


        // -----------------------------------------------------------------
        // Trading Hours (strategy clock = server time + shift below)
        // -----------------------------------------------------------------
        [Parameter("Trading Hours Shift (hours, +3 on UTC server = GMT+3 defaults)", Group = "Trading Hours", DefaultValue = 0.0)]
        public double HoursShift { get; set; }


        [Parameter("Entry Window Start (HH:MM)", Group = "Trading Hours", DefaultValue = "16:30")]
        public string EntryTime { get; set; }


        [Parameter("Latest Entry Time (HH:MM)", Group = "Trading Hours", DefaultValue = "18:05")]
        public string MaxEntryTime { get; set; }


        [Parameter("Close All Positions Time (HH:MM)", Group = "Trading Hours", DefaultValue = "22:55")]
        public string ExitTime { get; set; }


        // -----------------------------------------------------------------
        // General
        // -----------------------------------------------------------------
        [Parameter("Label Prefix (unique per instance) [IVB]", Group = "General", DefaultValue = "IVB_")]
        public string IvbLabelPrefix { get; set; }


        [Parameter("Label Prefix (unique per instance) [ORB]", Group = "General", DefaultValue = "ORB_")]
        public string OrbLabelPrefix { get; set; }

        // =====================================================================
        // ORB STRATEGY - PARAMETERS
        // Port of the verified OrbVerifyBotNAS100 build (the tick-driven
        // opening-range breakout that reproduced python/orb_tick_bt.py on the
        // NAS100 campaign). Defaults are the rr2/brk3 finalist:
        // 120m 04:00->16:00 broker, trend 20d / 1%, breaker 3, rr 2,
        // buffer 10 points, $100 fixed risk.
        // =====================================================================
        [Parameter("ORB STRATEGY parameters below", Group = "======== ORB DIVIDER ========", DefaultValue = "")]
        public string OrbStrategyDivider { get; set; }


        [Parameter("Range Minutes", Group = "ORB Session", DefaultValue = 120)]
        public int OrbRangeMinutes { get; set; }


        [Parameter("Session Start Hour (Broker Clock)", Group = "ORB Session", DefaultValue = 4)]
        public int OrbSessionStartHour { get; set; }


        [Parameter("Session Start Minute", Group = "ORB Session", DefaultValue = 0)]
        public int OrbSessionStartMinute { get; set; }


        [Parameter("Session End Hour (Broker Clock)", Group = "ORB Session", DefaultValue = 16)]
        public int OrbSessionEndHour { get; set; }


        [Parameter("Session End Minute", Group = "ORB Session", DefaultValue = 0)]
        public int OrbSessionEndMinute { get; set; }


        [Parameter("Broker UTC Offset (Hours)", Group = "ORB Session", DefaultValue = 3)]
        public int OrbBrokerUtcOffsetHours { get; set; }


        [Parameter("Trade Longs", Group = "ORB Breakout", DefaultValue = true)]
        public bool OrbTradeLongs { get; set; }


        [Parameter("Trade Shorts", Group = "ORB Breakout", DefaultValue = true)]
        public bool OrbTradeShorts { get; set; }


        [Parameter("Breakout Buffer (Points)", Group = "ORB Breakout", DefaultValue = 10.0)]
        public double OrbBufferPips { get; set; }


        [Parameter("Take Profit (R Multiple, 0 = off)", Group = "ORB Breakout", DefaultValue = 2.0)]
        public double OrbRrTarget { get; set; }


        [Parameter("Trend Filter Days (0 = off)", Group = "ORB Trend Filter", DefaultValue = 20)]
        public int OrbTrendDays { get; set; }


        [Parameter("Trend Threshold (% Change)", Group = "ORB Trend Filter", DefaultValue = 1.0)]
        public double OrbTrendThresholdPct { get; set; }


        [Parameter("Fixed Risk Amount (Account Currency)", Group = "ORB Position Management", DefaultValue = 100.0)]
        public double OrbFixedRisk { get; set; }


        [Parameter("Max Lots", Group = "ORB Position Management", DefaultValue = 10.0)]
        public double OrbMaxLots { get; set; }


        [Parameter("Max Consecutive Losing Days (0 = off)", Group = "ORB Position Management", DefaultValue = 3)]
        public int OrbMaxConsecLosses { get; set; }

        // =====================================================================
        // TREND PULLBACK STRATEGY - PARAMETERS
        // Port of MultiSymbolTrendPullback.mq5 (long only): daily EMA regime
        // (fast > slow, close above fast, bullish daily momentum) + Entry-TF
        // EMA pullback entry + ATR stop loss + ATR trailing stop.
        // =====================================================================
        [Parameter("TREND PULLBACK A parameters below", Group = "======== PULLBACK DIVIDER ========", DefaultValue = "")]
        public string PullbackStrategyDivider { get; set; }


        [Parameter("Trade Symbols (| or , separated)", Group = "Trend Pullback A", DefaultValue = "EURUSD|GBPUSD|USDJPY|XAUUSD")]
        public string PullbackSymbols { get; set; }


        [Parameter("Entry Timeframe", Group = "Trend Pullback A", DefaultValue = "Hour")]
        public TimeFrame PullbackEntryTimeframe { get; set; }


        [Parameter("Entry EMA Period (Entry TF)", Group = "Trend Pullback A", DefaultValue = 20)]
        public int PullbackEntryEmaPeriod { get; set; }


        [Parameter("Daily Fast EMA Period", Group = "Trend Pullback A", DefaultValue = 50)]
        public int PullbackDailyFastEma { get; set; }


        [Parameter("Daily Slow EMA Period", Group = "Trend Pullback A", DefaultValue = 200)]
        public int PullbackDailySlowEma { get; set; }


        [Parameter("ATR Period (Entry TF)", Group = "Trend Pullback A", DefaultValue = 14)]
        public int PullbackAtrPeriod { get; set; }


        [Parameter("ATR Stop Loss Multiplier", Group = "Trend Pullback A", DefaultValue = 2.0)]
        public double PullbackSlAtrMultiplier { get; set; }


        [Parameter("ATR Trailing Stop Multiplier", Group = "Trend Pullback A", DefaultValue = 2.5)]
        public double PullbackTrailAtrMultiplier { get; set; }


        [Parameter("Risk Per Trade (%)", Group = "Trend Pullback A", DefaultValue = 1.0)]
        public double PullbackRiskPercent { get; set; }


        [Parameter("Label Prefix (unique per instance) [TPA]", Group = "Trend Pullback A", DefaultValue = "TPA_")]
        public string PullbackLabelPrefix { get; set; }


        // ---- Trend Pullback B ----
        // A second, fully independent pullback engine: own symbols, own
        // timeframe, own indicators, own risk, own label. It never sees A's
        // positions, so the two can run any parameter pair side by side.
        [Parameter("TREND PULLBACK B parameters below", Group = "======== PULLBACK B DIVIDER ========", DefaultValue = "")]
        public string PullbackBDivider { get; set; }


        [Parameter("Trade Symbols (| or , separated)", Group = "Trend Pullback B", DefaultValue = "EURUSD|GBPUSD|USDJPY|XAUUSD")]
        public string PullbackBSymbols { get; set; }


        [Parameter("Entry Timeframe", Group = "Trend Pullback B", DefaultValue = "Hour4")]
        public TimeFrame PullbackBEntryTimeframe { get; set; }


        [Parameter("Entry EMA Period (Entry TF)", Group = "Trend Pullback B", DefaultValue = 20)]
        public int PullbackBEntryEmaPeriod { get; set; }


        [Parameter("Daily Fast EMA Period", Group = "Trend Pullback B", DefaultValue = 50)]
        public int PullbackBDailyFastEma { get; set; }


        [Parameter("Daily Slow EMA Period", Group = "Trend Pullback B", DefaultValue = 200)]
        public int PullbackBDailySlowEma { get; set; }


        [Parameter("ATR Period (Entry TF)", Group = "Trend Pullback B", DefaultValue = 14)]
        public int PullbackBAtrPeriod { get; set; }


        [Parameter("ATR Stop Loss Multiplier", Group = "Trend Pullback B", DefaultValue = 2.0)]
        public double PullbackBSlAtrMultiplier { get; set; }


        [Parameter("ATR Trailing Stop Multiplier", Group = "Trend Pullback B", DefaultValue = 2.5)]
        public double PullbackBTrailAtrMultiplier { get; set; }


        [Parameter("Risk Per Trade (%)", Group = "Trend Pullback B", DefaultValue = 1.0)]
        public double PullbackBRiskPercent { get; set; }


        [Parameter("Label Prefix (unique per instance) [TPB]", Group = "Trend Pullback B", DefaultValue = "TPB_")]
        public string PullbackBLabelPrefix { get; set; }

        // =====================================================================
        // BREAKOUT A - PARAMETERS
        // Asian-session range breakout, LONG ONLY. This is the strategy that
        // cleared both halves on the reference (long 03:00-06:00 / exit 17:00,
        // EMA 75 H1 gate, 1.2-pip range trim) and was then reproduced by the
        // port run: IS PF 1.37, OOS PF 1.43, equity DD 2.46% / 3.32%.
        //
        // Deliberately small: no shorts, no min/max range, no money limits,
        // no stop buffer. Those were all tested and either did nothing or
        // made the holdout worse, so they are not exposed here.
        // =====================================================================
        [Parameter("BREAKOUT A parameters below", Group = "======== BREAKOUT A DIVIDER ========", DefaultValue = "")]
        public string BreakoutADivider { get; set; }


        [Parameter("Symbol", Group = "Breakout A General", DefaultValue = "USDJPY")]
        public string BreakoutASymbol { get; set; }


        [Parameter("Range Start Hour", Group = "Breakout A General", DefaultValue = 3)]
        public int BreakoutARangeStartHour { get; set; }


        [Parameter("Range End Hour", Group = "Breakout A General", DefaultValue = 6)]
        public int BreakoutARangeEndHour { get; set; }


        [Parameter("Exit Hour", Group = "Breakout A General", DefaultValue = 17)]
        public int BreakoutAExitHour { get; set; }


        [Parameter("Range Trim (pips, shrinks both ends)", Group = "Breakout A General", DefaultValue = 1.2)]
        public double BreakoutARangeTrimPips { get; set; }


        [Parameter("Lots", Group = "Breakout A General", DefaultValue = 0.1)]
        public double BreakoutALots { get; set; }


        [Parameter("Session Clock (0=UTC, 1=broker GMT+2/+3, 2=CET/CEST)", Group = "Breakout A General", DefaultValue = 1)]
        public int BreakoutASessionClock { get; set; }


        [Parameter("Label Prefix (unique per instance) [BOA]", Group = "Breakout A General", DefaultValue = "BOA_")]
        public string BreakoutALabelPrefix { get; set; }


        [Parameter("Use EMA Trend Gate", Group = "Breakout A Trend", DefaultValue = true)]
        public bool BreakoutAUseEma { get; set; }


        [Parameter("EMA Period", Group = "Breakout A Trend", DefaultValue = 75)]
        public int BreakoutAEmaPeriod { get; set; }


        [Parameter("EMA Timeframe", Group = "Breakout A Trend", DefaultValue = "Hour")]
        public TimeFrame BreakoutAEmaTimeFrame { get; set; }

        // =====================================================================
        // BREAKOUT B (GOLD) - PARAMETERS
        // ---------------------------------------------------------------------
        // The gold session-range breakout verified in MT5 (FINDINGS 44):
        // range 03:00-08:00 UTC, exit 16:00 UTC, stop 1.25% of the entry
        // price, entry $0.10 inside the range edge, both sides, ONE entry per
        // day, the relative-range filter (today's window range against the
        // mean of the last 20 same-window ranges) and a spread cap.
        //
        // MT5 2018-2026 at 0.03 lot: +$7,820, PF 1.30, max DD $904 (9.0% of
        // a $10k account). At 0.02 lot: +$5,213, max DD $603 (6.0%).
        //
        // The window is expressed in UTC, not in broker time: the Pepperstone
        // server clock is GMT+2 in winter and GMT+3 in summer, so a broker
        // clock window would drift by an hour through the year. That drift
        // is what the old MT5 convention got wrong (FINDINGS 44, bug 1).
        // =====================================================================
        [Parameter("BREAKOUT B parameters below", Group = "======== BREAKOUT B DIVIDER ========", DefaultValue = "")]
        public string BreakoutBDivider { get; set; }

        [Parameter("Symbol", Group = "Breakout B General", DefaultValue = "XAUUSD")]
        public string BreakoutBSymbol { get; set; }

        [Parameter("Range Start Hour (UTC)", Group = "Breakout B General", DefaultValue = 3)]
        public int BreakoutBRangeStartHour { get; set; }

        [Parameter("Range End Hour (UTC)", Group = "Breakout B General", DefaultValue = 8)]
        public int BreakoutBRangeEndHour { get; set; }

        [Parameter("Exit Hour (UTC)", Group = "Breakout B General", DefaultValue = 16)]
        public int BreakoutBExitHour { get; set; }


        [Parameter("Exit Minute (UTC)", Group = "Breakout B General", DefaultValue = 0)]
        public int BreakoutBExitMinute { get; set; }

        [Parameter("Range Trim (price, gold)", Group = "Breakout B General", DefaultValue = 0.10)]
        public double BreakoutBRangeTrim { get; set; }

        [Parameter("Stop (% of entry price)", Group = "Breakout B General", DefaultValue = 1.25)]
        public double BreakoutBStopPct { get; set; }

        [Parameter("Lots", Group = "Breakout B General", DefaultValue = 0.02)]
        public double BreakoutBLots { get; set; }

        [Parameter("Label Prefix (unique per instance) [BOB]", Group = "Breakout B General", DefaultValue = "BOB_")]
        public string BreakoutBLabelPrefix { get; set; }

        [Parameter("Relative Range Min (0=off)", Group = "Breakout B Filter", DefaultValue = 0.70)]
        public double BreakoutBRelRangeMin { get; set; }

        [Parameter("Relative Range Lookback (sessions)", Group = "Breakout B Filter", DefaultValue = 20)]
        public int BreakoutBRelRangeLookback { get; set; }

        [Parameter("Max Spread (% of price, 0=off)", Group = "Breakout B Filter", DefaultValue = 0.0)]
        public double BreakoutBMaxSpreadPct { get; set; }

        [Parameter("Ignore Portfolio Position Cap", Group = "Breakout B Filter", DefaultValue = false)]
        public bool BreakoutBIgnorePositionCap { get; set; }

        [Parameter("History Start Date (yyyy-MM-dd, blank=off)", Group = "Breakout B Filter", DefaultValue = "")]
        public string BreakoutBHistoryStart { get; set; }

        [Parameter("Persist State Across Restarts (live only)", Group = "State", DefaultValue = true)]
        public bool PersistState { get; set; }

        [Parameter("Discard Saved State On This Start", Group = "State", DefaultValue = false)]
        public bool DiscardSavedState { get; set; }

        [Parameter("ORB Breaker Seed (from backtest export)", Group = "State", DefaultValue = "")]
        public string OrbBreakerSeed { get; set; }

        [Parameter("Simulate Live Warm-up (backtest only, for testing)", Group = "State", DefaultValue = false)]
        public bool SimulateLiveWarmup { get; set; }

        [Parameter("Max Profit (% of price, 0=off)", Group = "Breakout B Protect", DefaultValue = 0.0)]
        public double BreakoutBMaxProfitPct { get; set; }

        [Parameter("Use ATR Profit Trail", Group = "Breakout B Protect", DefaultValue = false)]
        public bool BreakoutBUseAtrTrail { get; set; }

        [Parameter("ATR Timeframe", Group = "Breakout B Protect", DefaultValue = "Minute15")]
        public TimeFrame BreakoutBAtrTimeframe { get; set; }

        [Parameter("ATR Period", Group = "Breakout B Protect", DefaultValue = 14, MinValue = 2)]
        public int BreakoutBAtrPeriod { get; set; }

        [Parameter("ATR Multiplier (trail distance)", Group = "Breakout B Protect", DefaultValue = 3.0, MinValue = 0.1)]
        public double BreakoutBAtrMult { get; set; }

        [Parameter("Start Trailing After Profit (% of price, 0=immediately)", Group = "Breakout B Protect", DefaultValue = 0.50)]
        public double BreakoutBAtrStartPct { get; set; }

        [Parameter("Locked Profit Once Active (% of entry)", Group = "Breakout B Protect", DefaultValue = 0.10)]
        public double BreakoutBLockPct { get; set; }

        [Parameter("One Entry Per Day", Group = "Breakout B Filter", DefaultValue = true)]
        public bool BreakoutBOneEntryPerDay { get; set; }

        [Parameter("Max Entries Per Day (when one-entry is off, 1-2)", Group = "Breakout B Filter", DefaultValue = 2)]
        public int BreakoutBMaxEntriesPerDay { get; set; }

        // =====================================================================
        // PROFIT LOCK - every strategy except CryptoEdge (which has its own, in its groups)
        // Once a position's floating profit (account currency, net of commission and swap)
        // reaches the trigger, its peak profit is tracked. If the profit later falls back by
        // more than the give-back percentage of that peak, the position is closed at market.
        // Off by default. It only protects profit that already exists; it never limits a loss.
        // =====================================================================

        [Parameter("Enable Profit Lock", Group = "Profit Lock IVB", DefaultValue = false)]
        public bool ProfitLockEnabledIvb { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock IVB", DefaultValue = 75.0, MinValue = 0.01)]
        public double ProfitLockTriggerIvb { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock IVB", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackIvb { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock ORB", DefaultValue = false)]
        public bool ProfitLockEnabledOrb { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock ORB", DefaultValue = 50.0, MinValue = 0.01)]
        public double ProfitLockTriggerOrb { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock ORB", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackOrb { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock Trend Pullback A", DefaultValue = false)]
        public bool ProfitLockEnabledPullbackA { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock Trend Pullback A", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerPullbackA { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock Trend Pullback A", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackPullbackA { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock Trend Pullback B", DefaultValue = false)]
        public bool ProfitLockEnabledPullbackB { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock Trend Pullback B", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerPullbackB { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock Trend Pullback B", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackPullbackB { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock Breakout A", DefaultValue = false)]
        public bool ProfitLockEnabledBreakoutA { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock Breakout A", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerBreakoutA { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock Breakout A", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackBreakoutA { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock Breakout B", DefaultValue = false)]
        public bool ProfitLockEnabledBreakoutB { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock Breakout B", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerBreakoutB { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock Breakout B", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackBreakoutB { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock Gotobi", DefaultValue = false)]
        public bool ProfitLockEnabledGotobi { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock Gotobi", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerGotobi { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock Gotobi", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackGotobi { get; set; }

        // =====================================================================
        // NAS100 MONDAY STRATEGY - PARAMETERS
        // Buy at the Monday day-open (UTC + offset), exit at the Tuesday close.
        // No stop loss. Daily bars are built from the tick stream.
        // =====================================================================
        [Parameter("Symbol", Group = "NAS100 Monday", DefaultValue = "NAS100")]
        public string MondaySymbol { get; set; }

        [Parameter("Broker UTC offset (hours)", Group = "NAS100 Monday", DefaultValue = 0, MinValue = -12, MaxValue = 14)]
        public int MondayBrokerUtcOffsetHours { get; set; }

        [Parameter("Fixed risk (account currency)", Group = "NAS100 Monday", DefaultValue = 100.0, MinValue = 0.0)]
        public double MondayFixedRisk { get; set; }

        [Parameter("Fixed lots (0 = use fixed risk)", Group = "NAS100 Monday", DefaultValue = 0.0, MinValue = 0.0)]
        public double MondayFixedLots { get; set; }

        [Parameter("Max lots", Group = "NAS100 Monday", DefaultValue = 10.0, MinValue = 0.0)]
        public double MondayMaxLots { get; set; }

        [Parameter("Trade longs", Group = "NAS100 Monday", DefaultValue = true)]
        public bool MondayTradeLongs { get; set; }

        [Parameter("Enable Profit Lock", Group = "Profit Lock NAS100 Monday", DefaultValue = false)]
        public bool ProfitLockEnabledMonday { get; set; }

        [Parameter("Profit Lock Trigger (account currency)", Group = "Profit Lock NAS100 Monday", DefaultValue = 100.0, MinValue = 0.01)]
        public double ProfitLockTriggerMonday { get; set; }

        [Parameter("Profit Lock Give-back (% of peak profit)", Group = "Profit Lock NAS100 Monday", DefaultValue = 50.0, MinValue = 1.0, MaxValue = 100.0)]
        public double ProfitLockGivebackMonday { get; set; }

        // =====================================================================

        // =====================================================================
        // CRYPTOEDGE STRATEGY - STATE
        // =====================================================================

        // ---- Internal state ----
        private class SymbolData
        {
            public CryptoEngine Engine;
            public string Name;
            public Symbol Symbol;
            public Bars Bars;
            public ExponentialMovingAverage Ema;
            public DateTime LastClosedCandleTime = DateTime.MinValue;
        }


        // One independent CryptoEdge engine: own symbols, own timeframe/settings,
        // own label. A and B never see each other's positions or orders.
        private class CryptoEngine
        {
            public string DisplayName;      // "CryptoEdge A" / "CryptoEdge B"
            public string Label;            // order label, e.g. "Multi CryptoEdge A"
            public string SymbolsCsv;
            public bool Enabled;
            public TimeFrame Timeframe;
            public int EmaLength;
            public int BreakoutBars;
            public int StopLossBars;
            public double RiskPerTrade;
            public bool AllowMultiplePositions;
            public int MaxPositions;

            // Profit lock (see the ProfitLock* parameters)
            public bool ProfitLockEnabled;
            public double ProfitLockTrigger;
            public double ProfitLockGiveback;
            // Peak floating profit per position id, tracked once the trigger has been reached.
            public readonly Dictionary<long, double> PeakProfit = new Dictionary<long, double>();

            public readonly List<SymbolData> Subscribed = new List<SymbolData>();
        }

        private CryptoEngine _cryptoA;
        private CryptoEngine _cryptoB;

        private const string CryptoLabelA = "Multi CryptoEdge A";
        private const string CryptoLabelB = "Multi CryptoEdge B";

        // =====================================================================
        // IVB STRATEGY - STATE
        // =====================================================================

        // =====================================================================
        // STATE
        // =====================================================================
        private Bars _dailyBars;

        private Bars _m1Bars;

        private Bars _confirmBars;


        private double _atrValue;

        private double _entryOpenPrice;

        private double _upperLevel;

        private double _lowerLevel;

        private double _stopDistance;


        private bool _setupReady;

        private bool _levelsCalculated;

        private bool _tradeTaken;

        private bool _ivbConfigOk;


        private DateTime _trackDate = DateTime.MinValue;

        private DateTime _lastConfirmBar = DateTime.MinValue;


        private int _entryHour;

        private int _entryMin;

        private int _maxEntryHour;

        private int _maxEntryMin;

        private int _exitHour;

        private int _exitMin;


        private int _cachedDailyCount = -1;

        private double _cachedShortAtr;

        private double _cachedLongAtr;

        // =====================================================================
        // PORTFOLIO GUARD - STATE
        // =====================================================================
        private DateTime _portfolioDay = DateTime.MinValue;
        private double _portfolioDailyRealized;
        private bool _portfolioFlattenedToday;

        // =====================================================================
        // ORB STRATEGY - STATE (fields mirror the verified OrbVerifyBotNAS100)
        // =====================================================================
        private Orb.Core.OrbStrategy _orbCore;
        private TimeSpan _orbBrokerOffset;

        // tick-driven range accumulation
        private double _orbHi, _orbLo;
        private int _orbRangeTicks;
        private bool _orbArmed;
        private int _orbLastMinuteSeen = -1;
        private int _orbFirstWindowMinute = -1;

        // Realised per-day R for the consecutive-loss breaker. Python keeps
        // day_pnl = sum(pnl_points / risk_points) per evaluated day and sits out
        // a day once MaxConsecLosses losing days stack up.
        private readonly List<double> _orbDayR = new List<double>();
        private double _orbTodayR;
        private double _orbPlannedRiskToday;
        private bool _orbTodayWindowTicks;

        // The day's resting-stop levels, kept by side. Measured on the 2024-07-08
        // gap fill: this platform attaches SL but DROPS the TP when the fill
        // starts already past it, so the per-tick scan compares against these
        // levels - the ones the arm placed - not whatever the platform kept.
        private double _orbLongSl, _orbLongTp, _orbShortSl, _orbShortTp;

        // How late the window's first tick may arrive before the day is refused.
        // A partial range is a narrower range, and a narrower range is the one
        // input that changes the trade. Measured over the 2,698 days in the
        // verify tick store: first tick in the window's FIRST minute on 2,696;
        // exceptions +1 min (2023-01-02) and a feed gap +24 min (2023-04-03).
        // Refusing at +30 accepts every day the verification traded.
        private const int OrbWindowStartToleranceMin = 30;

        // =====================================================================
        // TREND PULLBACK STRATEGY - STATE
        // =====================================================================
        private class PullbackSymbolData
        {
            public PullbackEngine Engine;
            public string Name;
            public Symbol Symbol;
            public Bars EntryBars;
            public Bars DailyBars;
            public ExponentialMovingAverage EntryEma;
            public ExponentialMovingAverage DailyFast;
            public ExponentialMovingAverage DailySlow;
            public AverageTrueRange Atr;
        }

        // One independent pullback engine (A or B): own symbols, own timeframe,
        // own indicators and risk, own order label. Positions are matched by
        // label prefix, so A never manages or even sees B's positions.
        private class PullbackEngine
        {
            public string DisplayName;      // "Trend Pullback A" / "Trend Pullback B"
            public string LabelPrefix;
            public bool Enabled;
            public string SymbolsCsv;
            public TimeFrame EntryTimeframe;
            public int EntryEmaPeriod;
            public int DailyFastEma;
            public int DailySlowEma;
            public int AtrPeriod;
            public double SlAtrMultiplier;
            public double TrailAtrMultiplier;
            public double RiskPercent;
            public readonly List<PullbackSymbolData> Symbols = new List<PullbackSymbolData>();
        }

        private readonly List<PullbackEngine> _pullbackEngines = new List<PullbackEngine>();

        private GotobiStrategy _gotobi;

        // =====================================================================
        // BREAKOUT A - STATE
        // =====================================================================
        private Symbol _boaSymbol;
        private Bars _boaBars;
        private ExponentialMovingAverage _boaEma;

        // tick-built range for the session
        private double _boaHi, _boaLo;
        private int _boaTicks;
        private int _boaFirstMinute = -1;
        private DateTime _boaDay = DateTime.MinValue;
        private bool _boaLocked;      // range frozen, orders evaluated
        private bool _boaPlaced;      // stop order sent for today
        private bool _boaFinished;    // exit hour reached, day over

        // =====================================================================
        // BREAKOUT B (GOLD) - STATE
        // =====================================================================
        private Symbol _bobSymbol;
        private TimeSpan _bobBrokerOffset = TimeSpan.Zero;   // server clock - UTC

        // tick-built range for the session
        private double _bobHi, _bobLo;
        private int _bobTicks;
        private DateTime _bobDay = DateTime.MinValue;
        private bool _bobLocked;      // range frozen, orders evaluated
        private bool _bobPlaced;      // stop orders sent for today
        private int _bobEntries;      // entries taken today
        private bool _bobSpreadBlocked;   // orders withdrawn by the spread rail
        private bool _bobFinished;    // exit hour reached, day over

        // Profit protection: once the trade is up StartPct, the stop follows
        // the best price seen since entry at ATR x Multiple, with a floor at
        // entry + LockPct. It only tightens and never sits inside the market.
        private Bars _bobAtrBars;
        private DateTime _bobAtrBarTime = DateTime.MinValue;
        private double _bobRangePct;   // the session's range in % of price

        // The relative-range filter averages today's window range against the
        // mean of the last N sessions. The list only holds the sessions this
        // instance has seen, so the filter needs ten sessions of history
        // before it can reject a day - the same "not enough history, trade
        // it" rule the Python engine uses.
        private List<double> _bobRangeHistory = new List<double>();

        // =====================================================================

        // =====================================================================
        // WARM-UP: every strategy starts with enough history behind it
        // ---------------------------------------------------------------------
        // A backtest (or a fresh live start) only has the bars the platform
        // loaded by default. Indicators and filters that need a long run-in
        // (EMAs, Wilder ATR, ORB's trend closes, Breakout B's range history)
        // would then differ depending on where the run starts. Each strategy
        // asks for what it needs BEFORE it builds its indicators, using
        // Bars.LoadMoreHistory(), and logs the result with a WARMUP prefix.
        // =====================================================================
        internal void WarmUpBars(Bars bars, int minCount, string tag)
        {
            if (bars == null || minCount <= 0) return;
            int guard = 0;
            while (bars.Count < minCount && guard < 300)
            {
                int before = bars.Count;
                try { bars.LoadMoreHistory(); }
                catch (Exception ex) { Print("WARMUP | {0}: LoadMoreHistory failed: {1}", tag, ex.Message); break; }
                if (bars.Count <= before) break;
                guard++;
            }
            DateTime oldest = bars.Count > 0 ? bars.OpenTimes[0] : DateTime.MinValue;
            if (bars.Count >= minCount)
                Print("WARMUP | {0}: {1} bars, oldest {2:yyyy-MM-dd} (needed {3})", tag, bars.Count, oldest, minCount);
            else
                Print("WARMUP | WARNING {0}: only {1} bars available, oldest {2:yyyy-MM-dd}, wanted {3} - early values may differ from a longer run",
                      tag, bars.Count, oldest, minCount);
        }

        internal void WarmUpBarsToDate(Bars bars, DateTime wantedUtc, string tag)
        {
            if (bars == null) return;
            int guard = 0;
            while (bars.Count > 0 && bars.OpenTimes[0] > wantedUtc && guard < 500)
            {
                int before = bars.Count;
                try { bars.LoadMoreHistory(); }
                catch (Exception ex) { Print("WARMUP | {0}: LoadMoreHistory failed: {1}", tag, ex.Message); break; }
                if (bars.Count <= before) break;
                guard++;
            }
            DateTime oldest = bars.Count > 0 ? bars.OpenTimes[0] : DateTime.MinValue;
            if (oldest <= wantedUtc)
                Print("WARMUP | {0}: {1} bars, oldest {2:yyyy-MM-dd HH:mm} (wanted back to {3:yyyy-MM-dd})", tag, bars.Count, oldest, wantedUtc);
            else
                Print("WARMUP | WARNING {0}: oldest bar is {1:yyyy-MM-dd HH:mm}, wanted back to {2:yyyy-MM-dd} - early values may differ from a longer run",
                      tag, oldest, wantedUtc);
        }

        // =====================================================================
        // DUPLICATE-ORDER GUARD
        // ---------------------------------------------------------------------
        // Entry orders are placed once per day per side. After a crash or a
        // restart whose saved state is a moment out of date, the bot could think
        // it had not placed an order yet and place it again. Before placing an
        // entry order, the strategies ask this guard whether that side already
        // exists today as a pending order, an open position or a closed trade
        // with the same label, symbol and direction. If it does, the order is not
        // placed again. Works the same in backtests, where it never triggers
        // under normal operation.
        // =====================================================================
        private bool EntryAlreadyHandled(string label, string symbolName, TradeType type,
                                         DateTime sinceUtc, out string where)
        {
            where = null;
            foreach (var o in PendingOrders)
            {
                if (o.Label == label && o.SymbolName == symbolName && o.TradeType == type)
                {
                    where = "pending order";
                    return true;
                }
            }
            foreach (var p in Positions)
            {
                if (p.Label == label && p.SymbolName == symbolName && p.TradeType == type && p.EntryTime >= sinceUtc)
                {
                    where = "open position";
                    return true;
                }
            }
            foreach (var h in History)
            {
                if (h.Label == label && h.SymbolName == symbolName && h.TradeType == type && h.EntryTime >= sinceUtc)
                {
                    where = "closed trade from today";
                    return true;
                }
            }
            return false;
        }

        // ORB WARM-UP (backtest AND live)
        // ---------------------------------------------------------------------
        // Two things ORB carries from earlier days, both rebuilt from history so
        // a run starts with them in place. This runs the same way in a backtest
        // and on a live attach (a fresh prop-firm account, a new instance, a
        // restart with no usable saved state). If saved state from an earlier
        // live run exists it wins, and this does nothing.
        //
        // 1. The trend filter's daily closes: the last M1 close of each broker
        //    day (python's "last positive bid tick of the broker day"). A day
        //    whose range window has no bars is dropped, as python drops it.
        //
        // 2. The consecutive-loss breaker's day results. These come from trades,
        //    so the last OrbWarmReplayDays completed broker days are REPLAYED
        //    with ORB's own rules: range from bids in the window, buffer, stop
        //    at the opposite edge, take profit, trend side, the breaker itself,
        //    the late-first-tick refusal and the session-end exit. The replay
        //    uses TICK data (bid for the range, ask/bid for fills and exits,
        //    stop checked before target on every tick, like the live tick
        //    scan). A day falls back to minute bars only when the platform
        //    cannot supply tick data back to that day. Only the SIGN of each
        //    day's R matters to the breaker; costs are ignored.
        // ---------------------------------------------------------------------
        private const int OrbWarmReplayDays = 40;

        // ---------------------------------------------------------------------
        // LIVE-STYLE WARM-UP + BREAKER SEED
        // Loading weeks of index tick history on a live/cloud instance can run
        // the process out of memory (not catchable). Live runs therefore never
        // request ticks. The breaker's day results are instead seeded from a
        // backtest export ("ORB SEED EXPORT" line in the backtest log), pasted
        // into the ORB Breaker Seed parameter. Format: yyyy-MM-dd|R,R,R,...
        // SimulateLiveWarmup lets a backtest take the same path for testing.
        // ---------------------------------------------------------------------
        private const int OrbSeedMaxAgeDays = 30;

        private bool LiveStyleWarmup
        {
            get { return RunningMode == RunningMode.RealTime || SimulateLiveWarmup; }
        }

        private bool TryApplyOrbSeed()
        {
            if (string.IsNullOrWhiteSpace(OrbBreakerSeed)) return false;
            try
            {
                string[] parts = OrbBreakerSeed.Trim().Split('|');
                if (parts.Length != 2) { Print("ORB SEED | bad format - ignored"); return false; }

                DateTime through = DateTime.ParseExact(parts[0].Trim(), "yyyy-MM-dd", PsInv);
                var list = new List<double>();
                foreach (string s in parts[1].Split(','))
                {
                    double v;
                    if (double.TryParse(s, System.Globalization.NumberStyles.Float, PsInv, out v)) list.Add(v);
                }
                if (list.Count == 0) { Print("ORB SEED | no values - ignored"); return false; }

                DateTime todayLocal = (Server.TimeInUtc + _orbBrokerOffset).Date;
                int age = (int)(todayLocal - through).TotalDays;
                if (age > OrbSeedMaxAgeDays || age < 0)
                {
                    Print("ORB SEED | covers through {0:yyyy-MM-dd}, {1} days from today - ignored", through, age);
                    return false;
                }

                _orbDayR.Clear();
                _orbDayR.AddRange(list);
                Print("ORB SEED | applied {0} day results through {1:yyyy-MM-dd} ({2} days old) | losing streak {3} of {4}{5}",
                      list.Count, through, age, OrbLosingStreak(), OrbMaxConsecLosses,
                      age > 4 ? " | WARNING: days since the seed are missing" : "");
                return true;
            }
            catch (Exception ex)
            {
                Print("ORB SEED | failed: {0}", ex.Message);
                return false;
            }
        }

        private sealed class OrbWarmDay
        {
            public DateTime Date;
            public double Close;
            public double Hi = double.MinValue;
            public double Lo = double.MaxValue;
            public int FirstWinMin = -1;
            public int SFirst = -1;
            public int SLast = -1;
        }

        private void WarmUpOrbHistory()
        {
            if (_orbCore == null || !EnableOrbStrategy) return;

            bool needCloses = OrbTrendDays > 0 && _orbCore.CloseCount < OrbTrendDays + 1;
            bool needBreaker = OrbMaxConsecLosses > 0 && _orbDayR.Count == 0;

            // Live/cloud (or simulated): use the pasted seed instead of a tick replay.
            if (needBreaker && LiveStyleWarmup && TryApplyOrbSeed())
                needBreaker = false;
            if (!needCloses && !needBreaker) return;

            Bars m1 = MarketData.GetBars(TimeFrame.Minute, SymbolName);
            if (m1 == null || m1.Count == 0)
            {
                Print("ORB WARMUP | no minute bars - trend filter and breaker warm up from live data instead");
                return;
            }

            int replayDays = needBreaker ? OrbWarmReplayDays : 0;
            int needDays = Math.Max(OrbTrendDays, 0) + 6 + replayDays;
            DateTime nowUtc = Server.TimeInUtc;
            DateTime wanted = nowUtc.Date.AddDays(-(int)Math.Ceiling(needDays * 7.0 / 5.0 + 7.0));
            WarmUpBarsToDate(m1, wanted, "ORB minute history " + SymbolName);

            int startM = OrbSessionStartHour * 60 + OrbSessionStartMinute;
            int armM = startM + OrbRangeMinutes;
            int endM = OrbSessionEndHour * 60 + OrbSessionEndMinute;
            DateTime todayLocal = (nowUtc + _orbBrokerOffset).Date;

            // 1. split the minute history into broker days
            var days = new List<OrbWarmDay>();
            OrbWarmDay cur = null;
            for (int i = 0; i < m1.Count; i++)
            {
                DateTime local = m1.OpenTimes[i] + _orbBrokerOffset;
                if (local.Date >= todayLocal) break;
                if (cur == null || cur.Date != local.Date)
                {
                    if (cur != null && cur.FirstWinMin >= 0) days.Add(cur);
                    cur = new OrbWarmDay { Date = local.Date };
                }
                int m = local.Hour * 60 + local.Minute;
                cur.Close = m1.ClosePrices[i];
                if (m >= startM && m < armM)
                {
                    if (cur.FirstWinMin < 0) cur.FirstWinMin = m;
                    if (m1.HighPrices[i] > cur.Hi) cur.Hi = m1.HighPrices[i];
                    if (m1.LowPrices[i] < cur.Lo) cur.Lo = m1.LowPrices[i];
                }
                else if (m >= armM && m < endM)
                {
                    if (cur.SFirst < 0) cur.SFirst = i;
                    cur.SLast = i;
                }
            }
            if (cur != null && cur.FirstWinMin >= 0) days.Add(cur);

            if (days.Count == 0)
            {
                Print("ORB WARMUP | no completed days found in the minute history");
                return;
            }

            // 2. trend closes
            if (needCloses)
            {
                var closes = new List<double>();
                int firstIdx = Math.Max(0, days.Count - (OrbTrendDays + 6));
                for (int k = firstIdx; k < days.Count; k++) closes.Add(days[k].Close);
                // Day left unset on purpose: the first tick performs the normal
                // day roll, which applies the trend filter to these closes.
                _orbCore.RestoreState(DateTime.MinValue, 0.0, closes);
                Print("ORB WARMUP | seeded {0} daily closes ({1:F3} .. {2:F3}); trend filter needs {3}{4}",
                      closes.Count, closes[0], closes[closes.Count - 1], OrbTrendDays + 1,
                      closes.Count >= OrbTrendDays + 1 ? " - active from the first session" : " - NOT enough yet");
            }

            // 3. breaker: replay the recent days
            if (needBreaker)
            {
                double spr = Math.Max(0.0, Symbol.Spread);
                double buffer = OrbBufferPips * Symbol.TickSize;
                var simCore = new Orb.Core.OrbStrategy
                {
                    SessionStart = new TimeSpan(OrbSessionStartHour, OrbSessionStartMinute, 0),
                    SessionEnd = new TimeSpan(OrbSessionEndHour, OrbSessionEndMinute, 0),
                    RangeMinutes = OrbRangeMinutes,
                    TradeLongs = OrbTradeLongs,
                    TradeShorts = OrbTradeShorts,
                    BufferPips = OrbBufferPips,
                    PointSize = Symbol.TickSize,
                    UseTakeProfit = OrbRrTarget > 0,
                    RrTarget = OrbRrTarget > 0 ? OrbRrTarget : 1.0,
                    TrendDays = OrbTrendDays,
                    TrendThresholdPct = OrbTrendThresholdPct,
                };

                int simFrom = Math.Max(0, days.Count - OrbWarmReplayDays);

                // tick history for the replayed days (falls back to minute bars)
                Ticks ticks = null;
                Dictionary<DateTime, KeyValuePair<int, int>> tickDays = null;
                DateTime tickUsableFrom = DateTime.MaxValue;
                if (!LiveStyleWarmup)
                {
                    try
                    {
                        ticks = OrbLoadTicks(days[simFrom].Date, startM, out tickDays, out tickUsableFrom);
                    }
                    catch (Exception ex)
                    {
                        Print("ORB WARMUP | tick history unavailable ({0}) - replaying on minute bars", ex.Message);
                        ticks = null;
                    }
                }
                else
                {
                    Print("ORB WARMUP | live-style run - tick history skipped, replaying on minute bars");
                }

                var dayR = new List<double>();
                int wins = 0, losses = 0, fromTicks = 0, fromBars = 0;
                for (int k = simFrom; k < days.Count; k++)
                {
                    OrbWarmDay d = days[k];

                    var before = new List<double>();
                    for (int j = Math.Max(0, k - (OrbTrendDays + 3)); j < k; j++) before.Add(days[j].Close);
                    simCore.RestoreState(DateTime.MinValue, 0.0, before);
                    simCore.RollDay(d.Date, false);

                    int streak = 0;
                    for (int j = dayR.Count - 1; j >= 0 && dayR[j] < 0.0; j--) streak++;
                    bool breakerOk = streak < OrbMaxConsecLosses;

                    double r = 0.0;
                    if (breakerOk && (simCore.AllowLong || simCore.AllowShort))
                    {
                        KeyValuePair<int, int> span;
                        if (ticks != null && d.Date >= tickUsableFrom && tickDays.TryGetValue(d.Date, out span))
                        {
                            r = OrbReplayDayTicks(ticks, span.Key, span.Value, simCore.AllowLong, simCore.AllowShort,
                                                  buffer, startM, armM, endM);
                            fromTicks++;
                        }
                        else if (d.FirstWinMin - startM < OrbWindowStartToleranceMin && d.SFirst >= 0 && d.Hi > double.MinValue)
                        {
                            if (simCore.AllowLong) r += OrbReplaySide(m1, d, true, buffer, spr);
                            if (simCore.AllowShort) r += OrbReplaySide(m1, d, false, buffer, spr);
                            fromBars++;
                        }
                    }
                    dayR.Add(r);
                    if (r > 0.0) wins++;
                    else if (r < 0.0) losses++;
                }

                int keep = Math.Min(dayR.Count, 30);
                _orbDayR.Clear();
                _orbDayR.AddRange(dayR.GetRange(dayR.Count - keep, keep));
                Print("ORB WARMUP | breaker replayed over {0} days ({1} winning, {2} losing, {3} flat) | source: {4} tick-data days, {5} minute-bar days | streak at start {6} of {7}",
                      dayR.Count, wins, losses, dayR.Count - wins - losses, fromTicks, fromBars,
                      OrbLosingStreak(), OrbMaxConsecLosses);
                if (fromTicks == 0)
                    Print("ORB WARMUP | no tick data reached back far enough - the replay used minute bars (approximate)");
            }
        }

        // Loads tick history back to the first replayed day and indexes it by
        // broker day. A day is only usable when its whole range window is in
        // the loaded data.
        private Ticks OrbLoadTicks(DateTime firstDayLocal, int startM,
                                   out Dictionary<DateTime, KeyValuePair<int, int>> index, out DateTime usableFrom)
        {
            index = new Dictionary<DateTime, KeyValuePair<int, int>>();
            usableFrom = DateTime.MaxValue;

            Ticks ticks = MarketData.GetTicks(SymbolName);
            if (ticks == null || ticks.Count == 0)
            {
                Print("ORB WARMUP | the platform returned no tick data for {0}", SymbolName);
                return null;
            }

            DateTime wantedUtc = firstDayLocal - _orbBrokerOffset - TimeSpan.FromHours(2);
            int guard = 0;
            while (ticks.Count > 0 && ticks[0].Time > wantedUtc && guard < 4000)
            {
                int before = ticks.Count;
                ticks.LoadMoreHistory();
                if (ticks.Count <= before) break;
                guard++;
            }
            if (ticks.Count == 0) return null;

            DateTime oldestLocal = ticks[0].Time + _orbBrokerOffset;
            usableFrom = (oldestLocal.Hour * 60 + oldestLocal.Minute <= startM) ? oldestLocal.Date : oldestLocal.Date.AddDays(1);

            DateTime curDate = DateTime.MinValue;
            int curFirst = 0;
            for (int i = 0; i < ticks.Count; i++)
            {
                DateTime d = (ticks[i].Time + _orbBrokerOffset).Date;
                if (d != curDate)
                {
                    if (curDate != DateTime.MinValue) index[curDate] = new KeyValuePair<int, int>(curFirst, i - 1);
                    curDate = d;
                    curFirst = i;
                }
            }
            if (curDate != DateTime.MinValue) index[curDate] = new KeyValuePair<int, int>(curFirst, ticks.Count - 1);

            Print("WARMUP | ORB ticks {0}: {1} ticks, oldest {2:yyyy-MM-dd HH:mm} (wanted back to {3:yyyy-MM-dd}); usable from broker day {4:yyyy-MM-dd}",
                  SymbolName, ticks.Count, ticks[0].Time, wantedUtc, usableFrom);
            return ticks;
        }

        // One broker day replayed tick by tick, exactly like the live bot:
        // range from the bids inside the window, orders at the first tick of
        // the first minute after the window (refused when the first window tick
        // came 30+ minutes late), long fills on the ask, short fills on the
        // bid, exits on every tick with the stop checked before the target,
        // and everything still open closed at the first tick at or after the
        // session end. Returns the day's total R (long + short).
        private double OrbReplayDayTicks(Ticks ticks, int i0, int i1, bool allowLong, bool allowShort,
                                         double buffer, int startM, int armM, int endM)
        {
            double hi = 0.0, lo = 0.0;
            int count = 0, firstWinMin = -1, armIdx = -1;
            for (int i = i0; i <= i1; i++)
            {
                Tick t = ticks[i];
                DateTime local = t.Time + _orbBrokerOffset;
                int m = local.Hour * 60 + local.Minute;
                if (m >= armM && m < endM) { armIdx = i; break; }
                if (m >= endM) break;
                if (m >= startM && m < armM && t.Bid > 0.0)
                {
                    if (count == 0) { hi = t.Bid; lo = t.Bid; firstWinMin = m; }
                    else { if (t.Bid > hi) hi = t.Bid; if (t.Bid < lo) lo = t.Bid; }
                    count++;
                }
            }
            if (armIdx < 0 || count == 0) return 0.0;
            if (firstWinMin - startM >= OrbWindowStartToleranceMin) return 0.0;

            double rr = OrbRrTarget;
            double lEntry = hi + buffer, lSl = lo, lRisk = lEntry - lSl;
            double sEntry = lo - buffer, sSl = hi, sRisk = sSl - sEntry;
            double lTp = (rr > 0.0 && lRisk > 0.0) ? lEntry + lRisk * rr : 0.0;
            double sTp = (rr > 0.0 && sRisk > 0.0) ? sEntry - sRisk * rr : 0.0;
            bool lDone = !allowLong || lRisk <= 0.0, sDone = !allowShort || sRisk <= 0.0;
            bool lFilled = false, sFilled = false;
            double lFill = 0.0, sFill = 0.0, lR = 0.0, sR = 0.0;
            double lastBid = 0.0, lastAsk = 0.0;

            for (int i = armIdx + 1; i <= i1 && !(lDone && sDone); i++)
            {
                Tick t = ticks[i];
                double bid = t.Bid, ask = t.Ask;
                if (bid <= 0.0 || ask <= 0.0) continue;
                DateTime local = t.Time + _orbBrokerOffset;
                int m = local.Hour * 60 + local.Minute;
                lastBid = bid; lastAsk = ask;
                if (m >= endM) break;

                if (!lDone)
                {
                    if (!lFilled && ask >= lEntry) { lFilled = true; lFill = ask; }
                    if (lFilled)
                    {
                        if (bid <= lSl || (lTp > 0.0 && bid >= lTp)) { lR = (bid - lFill) / lRisk; lDone = true; }
                    }
                }
                if (!sDone)
                {
                    if (!sFilled && bid <= sEntry) { sFilled = true; sFill = bid; }
                    if (sFilled)
                    {
                        if (ask >= sSl || (sTp > 0.0 && ask <= sTp)) { sR = (sFill - ask) / sRisk; sDone = true; }
                    }
                }
            }

            // session end (or end of data): close whatever is still open
            if (lFilled && !lDone && lastBid > 0.0) lR = (lastBid - lFill) / lRisk;
            if (sFilled && !sDone && lastAsk > 0.0) sR = (sFill - lastAsk) / sRisk;
            return lR + sR;
        }

        // One side of one replayed day, in R. Orders are live from the end of
        // the range to the session end; stop is checked before target, like
        // python's walk. Long fills on the ask (bid + spread), short on the bid.
        private double OrbReplaySide(Bars m1, OrbWarmDay d, bool isLong, double buffer, double spr)
        {
            double entry = isLong ? d.Hi + buffer : d.Lo - buffer;
            double sl = isLong ? d.Lo : d.Hi;
            double risk = Math.Abs(entry - sl);
            if (risk <= 0.0) return 0.0;
            double tp = OrbRrTarget > 0 ? (isLong ? entry + risk * OrbRrTarget : entry - risk * OrbRrTarget) : 0.0;

            bool filled = false;
            double fill = 0.0;
            for (int i = d.SFirst; i <= d.SLast; i++)
            {
                double o = m1.OpenPrices[i], h = m1.HighPrices[i], l = m1.LowPrices[i];
                if (!filled)
                {
                    if (isLong)
                    {
                        if (h + spr < entry) continue;
                        fill = Math.Max(entry, o + spr);
                    }
                    else
                    {
                        if (l > entry) continue;
                        fill = Math.Min(entry, o);
                    }
                    filled = true;
                }

                if (isLong)
                {
                    if (l <= sl) return ((o <= sl ? o : sl) - fill) / risk;
                    if (tp > 0.0 && h >= tp) return ((o >= tp ? o : tp) - fill) / risk;
                }
                else
                {
                    if (h + spr >= sl) return (fill - (o + spr >= sl ? o + spr : sl)) / risk;
                    if (tp > 0.0 && l + spr <= tp) return (fill - (o + spr <= tp ? o + spr : tp)) / risk;
                }
            }

            if (!filled) return 0.0;
            double endBid = m1.ClosePrices[d.SLast];
            return isLong ? (endBid - fill) / risk : (fill - (endBid + spr)) / risk;
        }

        // =====================================================================
        // STATE PERSISTENCE (live runs only)
        // ---------------------------------------------------------------------
        // Everything the strategies keep in memory that a restart would lose
        // is written to the instance's LocalStorage about once a second (only
        // when it changed, plus a heartbeat every 15 s) and on a clean stop,
        // then read back at the end of OnStart. Backtests never read or write
        // it, so they stay independent of any live state.
        //
        // The restored fields go back EXACTLY as saved, including the day
        // they belong to, so each strategy's own day-roll logic runs as it
        // would have without the restart. The one thing the code adds is a
        // downtime check: if the bot was off for more than two minutes while
        // a session range was being built, the range is incomplete, and that
        // day is skipped instead of trading a partial range.
        // =====================================================================
        // cTrader LocalStorage keys accept only Latin letters, digits and spaces
        // (no dots, underscores or dashes), so the old "MetaEq.state.v1" was
        // rejected on live/cloud runs and state was never saved or restored.
        private const string StateStorageKey = "MetaEqStateV1";
        private const double StateStaleDays = 10.0;
        private const double StateGapToleranceSec = 120.0;
        private const double StateHeartbeatSec = 15.0;

        private bool _stateOn;
        private string _stateLastBody = "";
        private DateTime _stateLastBuildUtc = DateTime.MinValue;
        private DateTime _stateLastWriteUtc = DateTime.MinValue;

        private static readonly System.Globalization.CultureInfo PsInv = System.Globalization.CultureInfo.InvariantCulture;

        private static string PsD(double v) { return v.ToString("R", PsInv); }
        private static string PsT(DateTime t) { return t.Ticks.ToString(PsInv); }
        private static string PsB(bool b) { return b ? "1" : "0"; }
        private static string PsL(List<double> l)
        {
            var parts = new List<string>();
            foreach (double v in l) parts.Add(v.ToString("R", PsInv));
            return string.Join(",", parts.ToArray());
        }
        private static void PsPut(System.Text.StringBuilder sb, string k, string v)
        {
            sb.Append(k).Append('=').Append(v).Append('\n');
        }

        private static double PgD(Dictionary<string, string> d, string k, double def = 0.0)
        {
            string s; double v;
            return d.TryGetValue(k, out s) && double.TryParse(s, System.Globalization.NumberStyles.Float, PsInv, out v) ? v : def;
        }
        private static int PgI(Dictionary<string, string> d, string k, int def = 0)
        {
            string s; int v;
            return d.TryGetValue(k, out s) && int.TryParse(s, System.Globalization.NumberStyles.Integer, PsInv, out v) ? v : def;
        }
        private static bool PgB(Dictionary<string, string> d, string k)
        {
            string s;
            return d.TryGetValue(k, out s) && s == "1";
        }
        private static DateTime PgT(Dictionary<string, string> d, string k)
        {
            string s; long v;
            if (d.TryGetValue(k, out s) && long.TryParse(s, System.Globalization.NumberStyles.Integer, PsInv, out v)
                && v >= DateTime.MinValue.Ticks && v <= DateTime.MaxValue.Ticks)
                return new DateTime(v);
            return DateTime.MinValue;
        }
        private static List<double> PgL(Dictionary<string, string> d, string k)
        {
            var list = new List<double>();
            string s;
            if (!d.TryGetValue(k, out s) || string.IsNullOrEmpty(s)) return list;
            foreach (string part in s.Split(','))
            {
                double v;
                if (double.TryParse(part, System.Globalization.NumberStyles.Float, PsInv, out v)) list.Add(v);
            }
            return list;
        }

        // True when the bot was down longer than the tolerance while today's
        // range window (startMin..endMin on the given clock) was running.
        private static bool PsDownDuringWindow(DateTime savedWall, DateTime nowWall, int startMin, int endMin)
        {
            if ((nowWall - savedWall).TotalSeconds <= StateGapToleranceSec) return false;
            DateTime ws = nowWall.Date.AddMinutes(startMin);
            DateTime we = nowWall.Date.AddMinutes(endMin);
            return savedWall < we && nowWall > ws;
        }

        private string PersistBody()
        {
            var sb = new System.Text.StringBuilder();

            // portfolio guard
            PsPut(sb, "pf.day", PsT(_portfolioDay));
            PsPut(sb, "pf.real", PsD(_portfolioDailyRealized));
            PsPut(sb, "pf.flat", PsB(_portfolioFlattenedToday));

            // IVB: the one-trade-per-day flag
            if (_ivbConfigOk)
            {
                PsPut(sb, "ivb.date", PsT(_trackDate));
                PsPut(sb, "ivb.taken", PsB(_tradeTaken));
            }

            // CryptoEdge: last candle evaluated per symbol, plus profit-lock peaks
            PersistCryptoBody(sb, "A", _cryptoA);
            PersistCryptoBody(sb, "B", _cryptoB);

            // profit lock peaks for the other strategies
            foreach (var plr in _profitLockRules)
                foreach (var plKv in plr.Peak)
                    PsPut(sb, "pl." + plr.Key + "." + plKv.Key.ToString(PsInv), PsD(plKv.Value));

            // NAS100 Monday: day state only (intraday high / low / close are not saved,
            // so the file is not rewritten on every tick)
            if (_monActive)
            {
                PsPut(sb, "mon.day", PsT(_monCurDay));
                PsPut(sb, "mon.have", PsB(_monHaveMonday));
                PsPut(sb, "mon.open", PsD(_monMondayOpen));
                PsPut(sb, "mon.rnext", _monRangeNext.ToString(PsInv));
                PsPut(sb, "mon.rcount", _monRangeCount.ToString(PsInv));
                PsPut(sb, "mon.ranges", PsL(new List<double>(_monRanges)));
            }

            // ORB
            if (_orbCore != null && EnableOrbStrategy)
            {
                PsPut(sb, "orb.day", PsT(_orbCore.CurrentDay));
                PsPut(sb, "orb.lastClose", PsD(_orbCore.LastCloseValue));
                PsPut(sb, "orb.closes", PsL(_orbCore.ClosesSnapshot(400)));
                PsPut(sb, "orb.dayR", PsL(_orbDayR.Count > 400 ? _orbDayR.GetRange(_orbDayR.Count - 400, 400) : _orbDayR));
                PsPut(sb, "orb.todayR", PsD(_orbTodayR));
                PsPut(sb, "orb.planned", PsD(_orbPlannedRiskToday));
                PsPut(sb, "orb.winTicks", PsB(_orbTodayWindowTicks));
                PsPut(sb, "orb.hi", PsD(_orbHi));
                PsPut(sb, "orb.lo", PsD(_orbLo));
                PsPut(sb, "orb.rangeTicks", _orbRangeTicks.ToString(PsInv));
                PsPut(sb, "orb.armed", PsB(_orbArmed));
                PsPut(sb, "orb.firstMin", _orbFirstWindowMinute.ToString(PsInv));
                PsPut(sb, "orb.lsl", PsD(_orbLongSl));
                PsPut(sb, "orb.ltp", PsD(_orbLongTp));
                PsPut(sb, "orb.ssl", PsD(_orbShortSl));
                PsPut(sb, "orb.stp", PsD(_orbShortTp));
            }

            // Breakout A
            if (_boaSymbol != null)
            {
                PsPut(sb, "boa.day", PsT(_boaDay));
                PsPut(sb, "boa.hi", PsD(_boaHi));
                PsPut(sb, "boa.lo", PsD(_boaLo));
                PsPut(sb, "boa.ticks", _boaTicks.ToString(PsInv));
                PsPut(sb, "boa.firstMin", _boaFirstMinute.ToString(PsInv));
                PsPut(sb, "boa.locked", PsB(_boaLocked));
                PsPut(sb, "boa.placed", PsB(_boaPlaced));
                PsPut(sb, "boa.finished", PsB(_boaFinished));
            }

            // Breakout B
            if (_bobSymbol != null)
            {
                PsPut(sb, "bob.day", PsT(_bobDay));
                PsPut(sb, "bob.hi", PsD(_bobHi));
                PsPut(sb, "bob.lo", PsD(_bobLo));
                PsPut(sb, "bob.ticks", _bobTicks.ToString(PsInv));
                PsPut(sb, "bob.locked", PsB(_bobLocked));
                PsPut(sb, "bob.placed", PsB(_bobPlaced));
                PsPut(sb, "bob.entries", _bobEntries.ToString(PsInv));
                PsPut(sb, "bob.spreadBlocked", PsB(_bobSpreadBlocked));
                PsPut(sb, "bob.finished", PsB(_bobFinished));
                PsPut(sb, "bob.rangePct", PsD(_bobRangePct));
                PsPut(sb, "bob.history", PsL(_bobRangeHistory));
            }

            return sb.ToString();
        }

        private void PersistCryptoBody(System.Text.StringBuilder sb, string tag, CryptoEngine engine)
        {
            if (engine == null) return;
            foreach (var sd in engine.Subscribed)
                if (sd != null && sd.Name != null && sd.LastClosedCandleTime != DateTime.MinValue)
                    PsPut(sb, "cr." + tag + "." + sd.Name, PsT(sd.LastClosedCandleTime));

            // profit lock: peak profit per armed position
            foreach (var kv in engine.PeakProfit)
                PsPut(sb, "cr.peak." + tag + "." + kv.Key.ToString(PsInv), PsD(kv.Value));
        }

        private void PersistSave(bool force)
        {
            if (!_stateOn) return;
            DateTime now = Server.TimeInUtc;
            if (!force && (now - _stateLastBuildUtc).TotalSeconds < 1.0) return;
            _stateLastBuildUtc = now;

            string body;
            try { body = PersistBody(); }
            catch (Exception ex) { Print("STATE | build failed: {0}", ex.Message); return; }

            bool changed = body != _stateLastBody;
            if (!force && !changed && (now - _stateLastWriteUtc).TotalSeconds < StateHeartbeatSec) return;

            try
            {
                string blob = "ver=1\n" + "savedAt=" + PsT(now) + "\n" + body;
                LocalStorage.SetString(StateStorageKey, blob, LocalStorageScope.Instance);
                LocalStorage.Flush(LocalStorageScope.Instance);
                _stateLastBody = body;
                _stateLastWriteUtc = now;
            }
            catch (Exception ex)
            {
                Print("STATE | save failed: {0}", ex.Message);
            }
        }

        private void PersistStart()
        {
            _stateOn = PersistState && RunningMode == RunningMode.RealTime;
            if (!_stateOn)
            {
                Print("STATE | persistence off ({0})", PersistState ? "not a live run" : "parameter off");
                return;
            }

            if (DiscardSavedState)
            {
                try
                {
                    LocalStorage.Remove(StateStorageKey, LocalStorageScope.Instance);
                    LocalStorage.Flush(LocalStorageScope.Instance);
                }
                catch (Exception ex) { Print("STATE | discard failed: {0}", ex.Message); }
                Print("STATE | saved state discarded by the parameter - starting fresh (switch the parameter off again)");
                return;
            }

            string blob = null;
            try { blob = LocalStorage.GetString(StateStorageKey, LocalStorageScope.Instance); }
            catch (Exception ex) { Print("STATE | read failed: {0}", ex.Message); return; }

            if (string.IsNullOrEmpty(blob))
            {
                Print("STATE | no saved state - starting fresh");
                return;
            }

            try { PersistRestore(blob); }
            catch (Exception ex) { Print("STATE | restore failed, continuing fresh: {0}", ex.Message); }
        }

        private void PersistRestore(string blob)
        {
            var d = new Dictionary<string, string>();
            foreach (string line in blob.Split('\n'))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                d[line.Substring(0, i)] = line.Substring(i + 1);
            }

            if (PgI(d, "ver", 0) != 1) { Print("STATE | unknown snapshot version - ignored"); return; }

            DateTime savedAt = PgT(d, "savedAt");
            DateTime nowUtc = Server.TimeInUtc;
            double ageDays = (nowUtc - savedAt).TotalDays;
            if (savedAt == DateTime.MinValue || ageDays < 0.0 || ageDays > StateStaleDays)
            {
                Print("STATE | snapshot from {0:yyyy-MM-dd HH:mm} UTC is {1:F1} days old - ignored", savedAt, ageDays);
                return;
            }

            Print("STATE | restoring snapshot saved {0:yyyy-MM-dd HH:mm:ss} UTC ({1:F0} s ago)",
                  savedAt, (nowUtc - savedAt).TotalSeconds);

            // portfolio guard
            if (d.ContainsKey("pf.day"))
            {
                _portfolioDay = PgT(d, "pf.day");
                _portfolioDailyRealized = PgD(d, "pf.real");
                _portfolioFlattenedToday = PgB(d, "pf.flat");
            }

            // IVB
            if (_ivbConfigOk && d.ContainsKey("ivb.date"))
            {
                _trackDate = PgT(d, "ivb.date");
                _tradeTaken = PgB(d, "ivb.taken");
            }

            // CryptoEdge
            RestoreCrypto(d, "A", _cryptoA);
            RestoreCrypto(d, "B", _cryptoB);

            // profit lock peaks for the other strategies
            foreach (var plr in _profitLockRules)
            {
                string plPrefix = "pl." + plr.Key + ".";
                foreach (var plKv in d)
                {
                    if (!plKv.Key.StartsWith(plPrefix, StringComparison.Ordinal)) continue;
                    long plId; double plPeak;
                    if (long.TryParse(plKv.Key.Substring(plPrefix.Length), System.Globalization.NumberStyles.Integer, PsInv, out plId) &&
                        double.TryParse(plKv.Value, System.Globalization.NumberStyles.Float, PsInv, out plPeak))
                        plr.Peak[plId] = plPeak;
                }
            }

            // NAS100 Monday
            if (_monActive && d.ContainsKey("mon.day"))
            {
                _monCurDay = PgT(d, "mon.day");
                _monHaveMonday = PgB(d, "mon.have");
                _monMondayOpen = PgD(d, "mon.open", double.NaN);
                _monRangeNext = Math.Max(0, Math.Min(_monRanges.Length - 1, PgI(d, "mon.rnext", 0)));
                _monRangeCount = Math.Max(0, Math.Min(_monRanges.Length, PgI(d, "mon.rcount", 0)));
                List<double> monR = PgL(d, "mon.ranges");
                for (int i = 0; i < _monRanges.Length && i < monR.Count; i++) _monRanges[i] = monR[i];

                // The day's open / high / low are unknown after a restart; they are
                // re-seeded from the first tick and that day's range is not booked.
                _monDayOpen = double.NaN; _monDayClose = double.NaN; _monDayHigh = double.NaN; _monDayLow = double.NaN;
                _monPartialDay = true;
                Print("MONDAY STATE | restored: day {0:yyyy-MM-dd} | holding {1} | {2} range(s) | Monday open {3}",
                      _monCurDay, _monHaveMonday, _monRangeCount, _monMondayOpen);
            }

            // ORB
            if (_orbCore != null && EnableOrbStrategy && d.ContainsKey("orb.day"))
            {
                _orbCore.RestoreState(PgT(d, "orb.day"), PgD(d, "orb.lastClose"), PgL(d, "orb.closes"));
                _orbDayR.Clear();
                _orbDayR.AddRange(PgL(d, "orb.dayR"));
                _orbTodayR = PgD(d, "orb.todayR");
                _orbPlannedRiskToday = PgD(d, "orb.planned");
                _orbTodayWindowTicks = PgB(d, "orb.winTicks");
                _orbHi = PgD(d, "orb.hi");
                _orbLo = PgD(d, "orb.lo");
                _orbRangeTicks = PgI(d, "orb.rangeTicks");
                _orbArmed = PgB(d, "orb.armed");
                _orbFirstWindowMinute = PgI(d, "orb.firstMin", -1);
                _orbLongSl = PgD(d, "orb.lsl");
                _orbLongTp = PgD(d, "orb.ltp");
                _orbShortSl = PgD(d, "orb.ssl");
                _orbShortTp = PgD(d, "orb.stp");

                DateTime nowLocal = nowUtc + _orbBrokerOffset;
                DateTime savedLocal = savedAt + _orbBrokerOffset;
                int oStart = OrbSessionStartHour * 60 + OrbSessionStartMinute;
                if (!_orbArmed && PsDownDuringWindow(savedLocal, nowLocal, oStart, oStart + OrbRangeMinutes))
                {
                    // Mark the day as decided without orders: the range is not complete.
                    _orbArmed = true;
                    Print("ORB RESTART | {0:yyyy-MM-dd HH:mm} | bot was down while the opening range formed - NO ORDERS today",
                          nowLocal);
                }
                Print("ORB STATE | restored: {0} trend closes, {1} day-R entries, losing streak {2}, armed {3}",
                      _orbCore.CloseCount, _orbDayR.Count, OrbLosingStreak(), _orbArmed);
            }

            // Breakout A
            if (_boaSymbol != null && d.ContainsKey("boa.day"))
            {
                _boaDay = PgT(d, "boa.day");
                _boaHi = PgD(d, "boa.hi");
                _boaLo = PgD(d, "boa.lo");
                _boaTicks = PgI(d, "boa.ticks");
                _boaFirstMinute = PgI(d, "boa.firstMin", -1);
                _boaLocked = PgB(d, "boa.locked");
                _boaPlaced = PgB(d, "boa.placed");
                _boaFinished = PgB(d, "boa.finished");

                DateTime nowWall = BoaWallClock(nowUtc);
                DateTime savedWall = BoaWallClock(savedAt);
                bool sameDay = _boaDay == nowWall.Date;
                bool rangeOpen = !(sameDay && _boaLocked);
                if (rangeOpen && PsDownDuringWindow(savedWall, nowWall, BreakoutARangeStartHour * 60, BreakoutARangeEndHour * 60))
                {
                    if (!sameDay)
                    {
                        // The roll the first tick would have done, minus the partial range.
                        if (OwnBreakoutAPositions().Count > 0) BreakoutAFlatten(); else BreakoutACancelPending();
                        _boaDay = nowWall.Date;
                        _boaHi = 0.0; _boaLo = 0.0; _boaTicks = 0; _boaFirstMinute = -1;
                        _boaFinished = false;
                    }
                    _boaLocked = true;
                    _boaPlaced = true;
                    Print("BOA RESTART | {0:yyyy-MM-dd HH:mm} | bot was down while the range formed - NO ORDERS today", nowWall);
                }
                Print("BOA STATE | restored: day {0:yyyy-MM-dd} locked {1} placed {2} finished {3}",
                      _boaDay, _boaLocked, _boaPlaced, _boaFinished);
            }

            // Breakout B
            if (_bobSymbol != null && d.ContainsKey("bob.day"))
            {
                _bobDay = PgT(d, "bob.day");
                _bobHi = PgD(d, "bob.hi");
                _bobLo = PgD(d, "bob.lo");
                _bobTicks = PgI(d, "bob.ticks");
                _bobLocked = PgB(d, "bob.locked");
                _bobPlaced = PgB(d, "bob.placed");
                _bobEntries = PgI(d, "bob.entries");
                _bobSpreadBlocked = PgB(d, "bob.spreadBlocked");
                _bobFinished = PgB(d, "bob.finished");
                _bobRangePct = PgD(d, "bob.rangePct");
                List<double> hist = PgL(d, "bob.history");
                if (hist.Count > 0) _bobRangeHistory = hist;

                bool sameDay = _bobDay == nowUtc.Date;
                bool rangeOpen = !(sameDay && _bobLocked);
                if (rangeOpen && PsDownDuringWindow(savedAt, nowUtc, BreakoutBRangeStartHour * 60, BreakoutBRangeEndHour * 60))
                {
                    if (!sameDay)
                    {
                        // The roll the first tick would have done, minus the partial range.
                        if (_bobDay != DateTime.MinValue && _bobRangePct > 0.0)
                        {
                            _bobRangeHistory.Add(_bobRangePct);
                            while (_bobRangeHistory.Count > BreakoutBRelRangeLookback)
                                _bobRangeHistory.RemoveAt(0);
                        }
                        if (OwnBreakoutBPositions().Count > 0) BreakoutBFlatten(); else BreakoutBCancelPending();
                        _bobDay = nowUtc.Date;
                        _bobHi = 0.0; _bobLo = 0.0; _bobTicks = 0; _bobRangePct = 0.0;
                        _bobEntries = 0; _bobSpreadBlocked = false; _bobFinished = false;
                    }
                    _bobLocked = true;
                    _bobPlaced = true;
                    Print("BOB RESTART | {0:yyyy-MM-dd HH:mm} | bot was down while the range formed - NO ORDERS today", nowUtc);
                }
                Print("BOB STATE | restored: day {0:yyyy-MM-dd} locked {1} placed {2} entries {3} finished {4} | {5} history sessions, mean {6:F3}%",
                      _bobDay, _bobLocked, _bobPlaced, _bobEntries, _bobFinished,
                      _bobRangeHistory.Count, BobHistoryMean());
            }
        }

        private void RestoreCrypto(Dictionary<string, string> d, string tag, CryptoEngine engine)
        {
            if (engine == null) return;
            foreach (var sd in engine.Subscribed)
            {
                if (sd == null || sd.Name == null) continue;
                DateTime t = PgT(d, "cr." + tag + "." + sd.Name);
                if (t != DateTime.MinValue) sd.LastClosedCandleTime = t;
            }

            // profit lock peaks
            string peakPrefix = "cr.peak." + tag + ".";
            foreach (var kv in d)
            {
                if (!kv.Key.StartsWith(peakPrefix, StringComparison.Ordinal)) continue;
                long id; double peak;
                if (long.TryParse(kv.Key.Substring(peakPrefix.Length), System.Globalization.NumberStyles.Integer, PsInv, out id) &&
                    double.TryParse(kv.Value, System.Globalization.NumberStyles.Float, PsInv, out peak))
                    engine.PeakProfit[id] = peak;
            }
        }

        // =====================================================================
        // LIFECYCLE (fans out to all strategies)
        // =====================================================================
        // =====================================================================
        // NAS100 MONDAY STRATEGY - LOGIC
        // =====================================================================
        // Rule: buy at the Monday day-open, exit at the Tuesday close. A "day" is
        // (UTC + MondayBrokerUtcOffsetHours).Date, built from the tick stream, so it
        // matches the Python minute-store aggregation used in the research.
        //
        // Sizing: MondayFixedLots > 0 -> that many lots; otherwise MondayFixedRisk is
        // converted to units using the average of the last 5 completed daily ranges,
        // floored at 0.5% of price. MondayMaxLots caps both.
        //
        // Differences from the standalone ORBPortfolio cBot:
        //  - obeys the portfolio guard and has its own duplicate-entry guard;
        //  - its day state is saved and restored (section 7), so a restart on a
        //    Monday does not buy a second time;
        //  - the profit lock is the shared one (Profit Lock NAS100 Monday group);
        //  - the switch gates ENTRIES only: an open Monday position is still
        //    closed on Tuesday if the switch is turned off while it is held.
        // There is no stop loss.
        // =====================================================================
        private const string MondayLabelPrefix = "MON ";

        private bool _monActive;
        private Symbol _monSymbol;
        private string _monSymbolName;
        private string _monLabel;
        private Action<SymbolTickEventArgs> _monTickHandler;

        private DateTime _monCurDay = DateTime.MinValue;
        private double _monDayOpen = double.NaN;
        private double _monDayClose = double.NaN;
        private double _monDayHigh = double.NaN;
        private double _monDayLow = double.NaN;
        private bool _monPartialDay;            // day state restored mid-day: its range is incomplete

        private readonly double[] _monRanges = new double[5];
        private int _monRangeNext;
        private int _monRangeCount;

        private bool _monHaveMonday;
        private double _monMondayOpen = double.NaN;

        private static bool MonLabelStartsWith(string label, string prefix)
        {
            return label != null && label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsOwnMondayPosition(Position pos)
        {
            return _monLabel != null && pos != null && MonLabelStartsWith(pos.Label, _monLabel);
        }

        private void MondayStart()
        {
            _monActive = false;

            bool holdsMonday = false;
            foreach (var pos in Positions)
                if (MonLabelStartsWith(pos.Label, MondayLabelPrefix)) { holdsMonday = true; break; }

            if (!EnableMondayStrategy && !holdsMonday)
            {
                Print("MONDAY | strategy off");
                return;
            }

            string name = string.IsNullOrWhiteSpace(MondaySymbol) ? "NAS100" : MondaySymbol.Trim();
            try { _monSymbol = Symbols.GetSymbol(name); }
            catch (Exception ex)
            {
                Print("MONDAY | SYMBOL ERROR | {0} | {1}", name, ex.Message);
                _monSymbol = null;
            }
            if (_monSymbol == null)
            {
                Print("MONDAY | DISABLED | symbol '{0}' is not in the market watch", name);
                return;
            }

            _monSymbolName = _monSymbol.Name;
            _monLabel = MondayLabelPrefix + _monSymbolName;
            _monActive = true;

            if (_monSymbolName.IndexOf("NAS100", StringComparison.OrdinalIgnoreCase) < 0)
                Print("MONDAY | WARNING | {0} does not look like NAS100; the Monday edge was validated on NAS100 only", _monSymbolName);

            if (!MonIsChartSymbol(_monSymbol))
            {
                _monTickHandler = e => MonOnTick(e.Ask, e.Bid);
                _monSymbol.Tick += _monTickHandler;
            }

            DateTime strategyNow = Server.TimeInUtc.AddHours(MondayBrokerUtcOffsetHours);
            Print("MONDAY | {0} | chart {1} | day offset {2}h | FixedRisk {3} | FixedLots {4} | MaxLots {5} | TradeLongs {6} | entries {7}",
                  _monSymbolName, SymbolName, MondayBrokerUtcOffsetHours, MondayFixedRisk,
                  MondayFixedLots, MondayMaxLots, MondayTradeLongs,
                  EnableMondayStrategy ? "on" : "OFF (managing an open position only)");
            Print("MONDAY | server {0:yyyy-MM-dd HH:mm:ss} | TimeInUtc {1:yyyy-MM-dd HH:mm:ss} | strategy day {2:yyyy-MM-dd}",
                  Server.Time, Server.TimeInUtc, strategyNow.Date);
        }

        private void MondayStop()
        {
            if (_monSymbol != null && _monTickHandler != null)
            {
                _monSymbol.Tick -= _monTickHandler;
                _monTickHandler = null;
            }
        }

        // The chart symbol's ticks arrive in OnTick; any other symbol is driven by its own Tick event.
        private void MondayTick()
        {
            if (!_monActive) return;
            if (MonIsChartSymbol(_monSymbol))
                MonOnTick(Symbol.Ask, Symbol.Bid);
        }

        private bool MonIsChartSymbol(Symbol sym)
        {
            return sym != null && string.Equals(sym.Name, Symbol.Name, StringComparison.OrdinalIgnoreCase);
        }

        private void MonOnTick(double ask, double bid)
        {
            if (!_monActive) return;
            if (ask <= 0 || bid <= 0) return;

            DateTime utc = Server.TimeInUtc;
            DateTime day = utc.AddHours(MondayBrokerUtcOffsetHours).Date;

            if (day != _monCurDay)
            {
                if (_monCurDay != DateTime.MinValue)
                    MonDayClosed(_monCurDay, _monDayClose);

                _monCurDay = day;
                _monDayOpen = ask;
                _monDayClose = bid;
                _monDayHigh = ask;
                _monDayLow = bid;
                _monPartialDay = false;

                if (day.DayOfWeek == DayOfWeek.Monday && EnableMondayStrategy && MondayTradeLongs && !_monHaveMonday)
                {
                    _monMondayOpen = _monDayOpen;
                    MonEnter(day, _monMondayOpen);
                    _monHaveMonday = true;
                }
            }
            else
            {
                if (double.IsNaN(_monDayOpen))
                {
                    // Restored mid-day: the open / high / low of this day are unknown.
                    _monDayOpen = ask; _monDayHigh = ask; _monDayLow = bid; _monDayClose = bid;
                    _monPartialDay = true;
                    return;
                }
                _monDayClose = bid;
                if (ask > _monDayHigh) _monDayHigh = ask;
                if (bid < _monDayLow) _monDayLow = bid;
            }
        }

        private void MonDayClosed(DateTime day, double close)
        {
            double range = _monDayHigh - _monDayLow;
            if (!_monPartialDay && !double.IsNaN(range) && range > 0)
            {
                _monRanges[_monRangeNext] = range;
                _monRangeNext = (_monRangeNext + 1) % _monRanges.Length;
                if (_monRangeCount < _monRanges.Length) _monRangeCount++;
            }

            if (_monHaveMonday && day.DayOfWeek == DayOfWeek.Tuesday)
            {
                Print("MONDAY | EXIT | day {0:yyyy-MM-dd} | close {1} | PTS {2:F1}",
                      day, close, close - _monMondayOpen);

                foreach (var p in Positions.ToArray())
                    if (p.SymbolName == _monSymbolName && p.TradeType == TradeType.Buy &&
                        MonLabelStartsWith(p.Label, _monLabel))
                        ClosePosition(p);

                _monHaveMonday = false;
            }
        }

        private void MonEnter(DateTime day, double open)
        {
            if (open <= 0) return;

            if (IsPortfolioBlocked())
            {
                Print("MONDAY | GUARD | day {0:yyyy-MM-dd} | blocked by the portfolio guard - no entry", day);
                return;
            }

            string where;
            DateTime sinceUtc = day.AddHours(-MondayBrokerUtcOffsetHours);
            if (EntryAlreadyHandled(_monLabel, _monSymbolName, TradeType.Buy, sinceUtc, out where))
            {
                Print("MONDAY | DUPLICATE GUARD | day {0:yyyy-MM-dd} | a {1} already exists for today - NOT placed again", day, where);
                return;
            }

            double units = MonUnits(open);
            if (units <= 0)
            {
                Print("MONDAY | SKIP | day {0:yyyy-MM-dd} | units 0", day);
                return;
            }

            var res = ExecuteMarketOrder(TradeType.Buy, _monSymbolName, units, _monLabel);
            if (res == null || !res.IsSuccessful)
                Print("MONDAY | BUY FAILED | day {0:yyyy-MM-dd} | open {1} units {2} | {3}",
                      day, open, units, res != null ? res.Error.ToString() : "null result");
            else
                Print("MONDAY | BUY | day {0:yyyy-MM-dd} | open {1} units {2}", day, open, units);
        }

        private double MonUnits(double entryPrice)
        {
            double step = _monSymbol.VolumeInUnitsStep;
            if (step <= 0) step = 0.01;
            double minUnits = _monSymbol.VolumeInUnitsMin;
            double lotSize = _monSymbol.LotSize;

            double units = minUnits;

            if (MondayFixedLots > 0)
            {
                // Fixed lot size: convert lots to units, then round down to the broker's volume step.
                if (lotSize > 0)
                    units = Math.Floor((MondayFixedLots * lotSize) / step) * step;
            }
            else if (MondayFixedRisk > 0)
            {
                double priceRisk = MonRiskDistance(entryPrice);
                double tickValue = _monSymbol.TickValue;
                double tickSize = _monSymbol.TickSize;
                if (priceRisk > 0 && tickValue > 0 && tickSize > 0)
                {
                    double ticks = priceRisk / tickSize;
                    double perUnit = tickValue * ticks;
                    if (perUnit > 0)
                        units = Math.Floor(MondayFixedRisk / perUnit / step) * step;
                }
            }

            if (lotSize > 0 && MondayMaxLots > 0)
            {
                double capLots = Math.Min(_monSymbol.VolumeInUnitsMax / lotSize, MondayMaxLots);
                double maxUnits = Math.Floor((capLots * lotSize) / step) * step;
                if (units > maxUnits) units = maxUnits;
            }

            if (units < minUnits) units = minUnits;
            return units;
        }

        private double MonRiskDistance(double entryPrice)
        {
            double sum = 0;
            for (int i = 0; i < _monRangeCount; i++) sum += _monRanges[i];
            double avg = _monRangeCount > 0 ? sum / _monRangeCount : 0;
            double floor = entryPrice * 0.005;
            return Math.Max(avg, floor);
        }

        // =====================================================================
        // PROFIT LOCK (all strategies except CryptoEdge, whose lock is in the CryptoEdge section)
        // =====================================================================
        private sealed class ProfitLockRule
        {
            public string Key;          // persistence key, e.g. "ivb"
            public string Name;
            public bool Enabled;
            public double Trigger;
            public double Giveback;
            public Func<Position, bool> Matches;
            public readonly Dictionary<long, double> Peak = new Dictionary<long, double>();
        }

        private readonly List<ProfitLockRule> _profitLockRules = new List<ProfitLockRule>();

        private void AddProfitLockRule(string key, string name, bool enabled, double trigger, double giveback,
                                       Func<Position, bool> matches)
        {
            _profitLockRules.Add(new ProfitLockRule
            {
                Key = key, Name = name, Enabled = enabled,
                Trigger = trigger, Giveback = giveback, Matches = matches
            });
        }

        private PullbackEngine FindPullbackEngine(string displayName)
        {
            foreach (var e in _pullbackEngines)
                if (e.DisplayName == displayName)
                    return e;
            return null;
        }

        private void ProfitLockStart()
        {
            _profitLockRules.Clear();
            AddProfitLockRule("ivb", "IVB", ProfitLockEnabledIvb, ProfitLockTriggerIvb, ProfitLockGivebackIvb,
                              p => IsOwnPosition(p));
            AddProfitLockRule("orb", "ORB", ProfitLockEnabledOrb, ProfitLockTriggerOrb, ProfitLockGivebackOrb,
                              p => IsOwnOrbPosition(p));
            AddProfitLockRule("tpa", "Trend Pullback A", ProfitLockEnabledPullbackA, ProfitLockTriggerPullbackA, ProfitLockGivebackPullbackA,
                              p => { var e = FindPullbackEngine("Trend Pullback A"); return e != null && IsOwnPullbackPosition(p, e); });
            AddProfitLockRule("tpb", "Trend Pullback B", ProfitLockEnabledPullbackB, ProfitLockTriggerPullbackB, ProfitLockGivebackPullbackB,
                              p => { var e = FindPullbackEngine("Trend Pullback B"); return e != null && IsOwnPullbackPosition(p, e); });
            AddProfitLockRule("boa", "Breakout A", ProfitLockEnabledBreakoutA, ProfitLockTriggerBreakoutA, ProfitLockGivebackBreakoutA,
                              p => IsOwnBreakoutAPosition(p));
            AddProfitLockRule("bob", "Breakout B", ProfitLockEnabledBreakoutB, ProfitLockTriggerBreakoutB, ProfitLockGivebackBreakoutB,
                              p => IsOwnBreakoutBPosition(p));
            AddProfitLockRule("gto", "Gotobi", ProfitLockEnabledGotobi, ProfitLockTriggerGotobi, ProfitLockGivebackGotobi,
                              p => _gotobi != null && _gotobi.IsOwnPosition(p));
            AddProfitLockRule("mon", "NAS100 Monday", ProfitLockEnabledMonday, ProfitLockTriggerMonday, ProfitLockGivebackMonday,
                              p => IsOwnMondayPosition(p));

            bool any = false;
            foreach (var r in _profitLockRules)
            {
                Print("{0}: profit lock {1}", r.Name,
                      r.Enabled
                          ? string.Format("ON | trigger {0:F2} | give-back {1:F1}% of peak", r.Trigger, r.Giveback)
                          : "off");
                if (r.Enabled) any = true;
            }

            // One 1-second timer serves every strategy's lock (positions can be on any symbol).
            if (any)
                Timer.Start(TimeSpan.FromSeconds(1));
        }

        private void ProfitLockCheckAll()
        {
            bool any = false;
            foreach (var r in _profitLockRules)
                if (r.Enabled) { any = true; break; }
            if (!any)
                return;

            Position[] snapshot = Positions.ToArray();

            foreach (var rule in _profitLockRules)
            {
                if (!rule.Enabled)
                    continue;

                var open = new HashSet<long>();

                foreach (var pos in snapshot)
                {
                    if (pos.Label == null || !rule.Matches(pos))
                        continue;

                    open.Add(pos.Id);
                    double profit = pos.NetProfit;
                    double peak;

                    if (!rule.Peak.TryGetValue(pos.Id, out peak))
                    {
                        if (profit < rule.Trigger)
                            continue;                           // not armed yet

                        peak = profit;
                        rule.Peak[pos.Id] = peak;
                        Print("{0} PROFIT LOCK armed | {1} #{2} | profit {3:F2} reached trigger {4:F2} | floor {5:F2}",
                              rule.Name, pos.SymbolName, pos.Id, profit, rule.Trigger,
                              peak * (1.0 - rule.Giveback / 100.0));
                    }
                    else if (profit > peak)
                    {
                        peak = profit;
                        rule.Peak[pos.Id] = peak;
                    }

                    double floor = peak * (1.0 - rule.Giveback / 100.0);
                    if (profit <= floor)
                    {
                        Print("{0} PROFIT LOCK exit | {1} #{2} | profit {3:F2} <= floor {4:F2} (peak {5:F2}, give-back {6:F1}%)",
                              rule.Name, pos.SymbolName, pos.Id, profit, floor, peak, rule.Giveback);
                        var result = ClosePosition(pos);
                        if (!result.IsSuccessful)
                            Print("{0} PROFIT LOCK close failed for #{1}: {2}", rule.Name, pos.Id, result.Error);
                    }
                }

                if (rule.Peak.Count > 0)
                {
                    var stale = new List<long>();
                    foreach (var id in rule.Peak.Keys)
                        if (!open.Contains(id))
                            stale.Add(id);
                    foreach (var id in stale)
                        rule.Peak.Remove(id);
                }
            }
        }

        protected override void OnStart()
        {
            CryptoStart();
            IvbStart();
            OrbStart();
            BreakoutAStart();
            BreakoutBStart();
            PullbackStart();
            _gotobi = new GotobiStrategy(this);
            _gotobi.Start();
            MondayStart();
            Positions.Closed += OnPortfolioPositionClosed;
            ProfitLockStart();       // before PersistStart so saved peaks can be restored
            PersistStart();          // saved state wins on a live restart
            WarmUpOrbHistory();      // fills only what the saved state did not
            Print("PortfolioBot started: CryptoEdge A+B + IVB + ORB + Breakout A (long only) + Breakout B (gold) + Trend Pullback B armed.");
        }

        protected override void OnStop()
        {
            // Backtest export of the ORB breaker day results, to paste into the
            // ORB Breaker Seed parameter on a live/cloud instance.
            if (RunningMode != RunningMode.RealTime && EnableOrbStrategy && _orbCore != null
                && _orbCore.CurrentDay != DateTime.MinValue && _orbDayR.Count > 0)
            {
                int keep = Math.Min(_orbDayR.Count, 30);
                string seed = _orbCore.CurrentDay.AddDays(-1).ToString("yyyy-MM-dd", PsInv) + "|" +
                              PsL(_orbDayR.GetRange(_orbDayR.Count - keep, keep));
                Print("ORB SEED EXPORT | [{0}]", seed);
            }

            PersistSave(true);
            Positions.Closed -= OnPortfolioPositionClosed;
            Positions.Closed -= OrbOnPositionClosed;
            Positions.Opened -= OrbOnPositionOpened;
            _gotobi?.Stop();
            MondayStop();
            CryptoOnStop();
            Print("PortfolioBot stopped.");
        }

        protected override void OnTick()
        {
            IvbTick();
            OrbTick();
            BreakoutATick();
            BreakoutBTick();
            _gotobi?.TickAll();
            MondayTick();
            PersistSave(false);
        }

        // =====================================================================
        // PORTFOLIO GUARD - LOGIC
        // =====================================================================
        private string IvbLabelPrefixValue()
        {
            return string.IsNullOrEmpty(IvbLabelPrefix) ? "IVB_" : IvbLabelPrefix.Trim();
        }

        private bool IsOwnPortfolioPosition(Position pos)
        {
            if (pos.Label == null)
                return false;
            if (_gotobi != null && _gotobi.IsOwnPosition(pos))
                return true;
            if (pos.Label == CryptoLabelA || pos.Label == CryptoLabelB)
                return true;
            if (IsOwnMondayPosition(pos))
                return true;
            if (pos.Label.StartsWith(IvbLabelPrefixValue(), StringComparison.Ordinal))
                return true;
            if (pos.Label.StartsWith(OrbLabelPrefixValue(), StringComparison.Ordinal))
                return true;
            foreach (var e in _pullbackEngines)
                if (pos.Label.StartsWith(PullbackPrefix(e), StringComparison.Ordinal))
                    return true;
            if (pos.Label.StartsWith(BoaPrefix(), StringComparison.Ordinal))
                return true;
            if (pos.Label.StartsWith(BobPrefix(), StringComparison.Ordinal))
                return true;
            return false;
        }

        private int CountPortfolioPositions()
        {
            int n = 0;
            foreach (var pos in Positions)
                if (IsOwnPortfolioPosition(pos))
                    n++;
            return n;
        }

        private void RefreshPortfolioDay()
        {
            var today = Server.Time.Date;
            if (today != _portfolioDay)
            {
                _portfolioDay = today;
                _portfolioDailyRealized = 0;
                _portfolioFlattenedToday = false;
            }
        }

        private bool IsPortfolioBlocked()
        {
            if (!EnablePortfolioGuard)
                return false;
            RefreshPortfolioDay();
            if (MaxPortfolioDailyLossUsd > 0 && _portfolioDailyRealized <= -Math.Abs(MaxPortfolioDailyLossUsd))
                return true;
            if (MaxCombinedPositions > 0 && CountPortfolioPositions() >= MaxCombinedPositions)
                return true;
            return false;
        }

        internal bool GotobiPortfolioBlocked()
        {
            return IsPortfolioBlocked();
        }

        private void TrackPortfolioClose(Position pos)
        {
            RefreshPortfolioDay();
            _portfolioDailyRealized += pos.NetProfit;
            if (!EnablePortfolioGuard || MaxPortfolioDailyLossUsd <= 0)
                return;
            if (_portfolioDailyRealized <= -Math.Abs(MaxPortfolioDailyLossUsd) && !_portfolioFlattenedToday)
            {
                Print($"PORTFOLIO GUARD: daily loss {_portfolioDailyRealized.ToString("F2")} hit limit {(-Math.Abs(MaxPortfolioDailyLossUsd)).ToString("F2")}. New entries blocked." +
                      (FlattenOnPortfolioGuardTrip ? " Flattening all portfolio positions." : ""));
                if (FlattenOnPortfolioGuardTrip)
                {
                    _portfolioFlattenedToday = true;
                    FlattenPortfolio("portfolio daily loss limit");
                }
            }
        }

        private void OnPortfolioPositionClosed(PositionClosedEventArgs args)
        {
            if (IsOwnPortfolioPosition(args.Position))
                TrackPortfolioClose(args.Position);
        }

        private void FlattenPortfolio(string reason)
        {
            var toClose = new List<Position>();
            foreach (var pos in Positions)
                if (IsOwnPortfolioPosition(pos))
                    toClose.Add(pos);
            foreach (var pos in toClose)
            {
                try { pos.Close(); }
                catch (Exception ex) { Print($"Portfolio flatten failed on {pos.Label} ({reason}): {ex.Message}"); }
            }
            if (toClose.Count > 0)
                Print($"PORTFOLIO FLATTEN ({reason}): closed {toClose.Count} position(s).");

            // ORB and Breakout B hold resting entry orders; a portfolio flatten
            // must take those out too, or they could fill after the trip.
            int orbPending = OrbCancelPending();
            if (orbPending > 0)
                Print($"PORTFOLIO FLATTEN ({reason}): cancelled {orbPending} ORB pending order(s).");
            int bobPending = BreakoutBCancelPending();
            if (bobPending > 0)
                Print($"PORTFOLIO FLATTEN ({reason}): cancelled {bobPending} Breakout B pending order(s).");
        }

        // =====================================================================
        // CRYPTOEDGE STRATEGY - LOGIC
        // =====================================================================

        //+------------------------------------------------------------------+
        //| OnStart                                                          |
        //+------------------------------------------------------------------+
        private void CryptoStart()
        {
            _cryptoA = new CryptoEngine
            {
                DisplayName = "CryptoEdge A",
                Label = CryptoLabelA,
                SymbolsCsv = CryptoSymbolsA,
                Enabled = EnableCryptoEdgeAStrategy,
                Timeframe = CryptoTimeframeA,
                EmaLength = EmaLengthA,
                BreakoutBars = BreakoutBarsA,
                StopLossBars = StopLossBarsA,
                RiskPerTrade = RiskPerTradeA,
                AllowMultiplePositions = AllowMultiplePositionsA,
                MaxPositions = MaxPositionsA,
                ProfitLockEnabled = ProfitLockEnabledA,
                ProfitLockTrigger = ProfitLockTriggerA,
                ProfitLockGiveback = ProfitLockGivebackA
            };
            _cryptoB = new CryptoEngine
            {
                DisplayName = "CryptoEdge B",
                Label = CryptoLabelB,
                SymbolsCsv = CryptoSymbolsB,
                Enabled = EnableCryptoEdgeBStrategy,
                Timeframe = CryptoTimeframeB,
                EmaLength = EmaLengthB,
                BreakoutBars = BreakoutBarsB,
                StopLossBars = StopLossBarsB,
                RiskPerTrade = RiskPerTradeB,
                AllowMultiplePositions = AllowMultiplePositionsB,
                MaxPositions = MaxPositionsB,
                ProfitLockEnabled = ProfitLockEnabledB,
                ProfitLockTrigger = ProfitLockTriggerB,
                ProfitLockGiveback = ProfitLockGivebackB
            };
            CryptoStartEngine(_cryptoA);
            CryptoStartEngine(_cryptoB);

            // The profit lock watches open positions on every CryptoEdge symbol, not just the
            // chart symbol, so it runs on a 1-second timer instead of the chart's OnTick.
            foreach (var e in new[] { _cryptoA, _cryptoB })
                Print("{0}: profit lock {1}", e.DisplayName,
                      e.ProfitLockEnabled
                          ? string.Format("ON | trigger {0:F2} | give-back {1:F1}% of peak", e.ProfitLockTrigger, e.ProfitLockGiveback)
                          : "off");
            if (_cryptoA.ProfitLockEnabled || _cryptoB.ProfitLockEnabled)
                Timer.Start(TimeSpan.FromSeconds(1));
        }


        private void CryptoStartEngine(CryptoEngine engine)
        {
            var symbolNames = ResolveSymbols(engine);
            Print("{0}: will process [{1}]", engine.DisplayName, string.Join(", ", symbolNames));

            foreach (var name in symbolNames)
            {
                var symbol = Symbols.GetSymbol(name);
                if (symbol == null)
                {
                    Print("{0}: symbol not found: {1}", engine.DisplayName, name);
                    continue;
                }

                Bars bars = MarketData.GetBars(engine.Timeframe, name);
                if (bars == null)
                {
                    Print("{0}: could not load bars for: {1}", engine.DisplayName, name);
                    continue;
                }
                WarmUpBars(bars, engine.EmaLength * 5, engine.DisplayName + " " + name + " " + engine.Timeframe);
                ExponentialMovingAverage ema = Indicators.ExponentialMovingAverage(bars.ClosePrices, engine.EmaLength);

                var data = new SymbolData
                {
                    Engine = engine,
                    Name = name,
                    Symbol = symbol,
                    Bars = bars,
                    Ema = ema
                };

                if (symbol.VolumeInUnitsMin <= 0 || symbol.VolumeInUnitsMax <= 0 ||
                    symbol.VolumeInUnitsMax < symbol.VolumeInUnitsMin || symbol.VolumeInUnitsStep <= 0)
                {
                    Print("{0}: skipping {1} - broker reports unusable volume spec (Min={2}, Max={3}, Step={4})",
                          engine.DisplayName, name, symbol.VolumeInUnitsMin, symbol.VolumeInUnitsMax, symbol.VolumeInUnitsStep);
                    continue;
                }

                bars.BarOpened += _ => OnBarOpened(data);

                engine.Subscribed.Add(data);
                Print("{0}: subscribed {1} @ {2}", engine.DisplayName, name, engine.Timeframe);
                Print("  PipSize={0}, PipValue={1}, TickSize={2}, TickValue={3}, " +
                      "MinVol={4}, MaxVol={5}, StepVol={6}",
                      symbol.PipSize, symbol.PipValue, symbol.TickSize, symbol.TickValue,
                      symbol.VolumeInUnitsMin, symbol.VolumeInUnitsMax, symbol.VolumeInUnitsStep);
            }

            Print("{0} started ({1} symbols)", engine.DisplayName, engine.Subscribed.Count);
        }


        protected override void OnTimer()
        {
            CryptoProfitLockCheck(_cryptoA);
            CryptoProfitLockCheck(_cryptoB);
            ProfitLockCheckAll();
        }


        //+------------------------------------------------------------------+
        //| Profit lock: close a position that gives back too much of its    |
        //| peak profit once the trigger amount has been reached             |
        //+------------------------------------------------------------------+
        private void CryptoProfitLockCheck(CryptoEngine engine)
        {
            if (engine == null || !engine.ProfitLockEnabled)
                return;

            var open = new HashSet<long>();

            // Runs for open positions even if the strategy switch is off, like the stop trailing.
            foreach (var pos in Positions.FindAll(engine.Label))
            {
                open.Add(pos.Id);
                double profit = pos.NetProfit;
                double peak;

                if (!engine.PeakProfit.TryGetValue(pos.Id, out peak))
                {
                    if (profit < engine.ProfitLockTrigger)
                        continue;                               // not armed yet

                    peak = profit;
                    engine.PeakProfit[pos.Id] = peak;
                    Print("{0} PROFIT LOCK armed | {1} #{2} | profit {3:F2} reached trigger {4:F2} | floor {5:F2}",
                          engine.DisplayName, pos.SymbolName, pos.Id, profit, engine.ProfitLockTrigger,
                          peak * (1.0 - engine.ProfitLockGiveback / 100.0));
                }
                else if (profit > peak)
                {
                    peak = profit;
                    engine.PeakProfit[pos.Id] = peak;
                }

                double floor = peak * (1.0 - engine.ProfitLockGiveback / 100.0);
                if (profit <= floor)
                {
                    Print("{0} PROFIT LOCK exit | {1} #{2} | profit {3:F2} <= floor {4:F2} (peak {5:F2}, give-back {6:F1}%)",
                          engine.DisplayName, pos.SymbolName, pos.Id, profit, floor, peak, engine.ProfitLockGiveback);
                    var result = ClosePosition(pos);
                    if (!result.IsSuccessful)
                        Print("{0} PROFIT LOCK close failed for #{1}: {2}", engine.DisplayName, pos.Id, result.Error);
                }
            }

            // Forget peaks of positions that no longer exist.
            if (engine.PeakProfit.Count > 0)
            {
                var stale = new List<long>();
                foreach (var id in engine.PeakProfit.Keys)
                    if (!open.Contains(id))
                        stale.Add(id);
                foreach (var id in stale)
                    engine.PeakProfit.Remove(id);
            }
        }


        private void CryptoOnStop()
        {
            Print("CryptoEdge stopped: A ({0} symbols), B ({1} symbols)",
                  _cryptoA != null ? _cryptoA.Subscribed.Count : 0,
                  _cryptoB != null ? _cryptoB.Subscribed.Count : 0);
        }


        //+------------------------------------------------------------------+
        //| Symbol list resolution                                           |
        //+------------------------------------------------------------------+
        private List<string> ResolveSymbols(CryptoEngine engine)
        {
            if (engine.SymbolsCsv == "CURRENT")
                return new List<string> { SymbolName };

            if (engine.SymbolsCsv == "ALL")
                return new List<string> { "BTCUSD", "XAUUSD", "USDJPY" };

            return (engine.SymbolsCsv ?? string.Empty)
                .Split('|')
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();
        }


        //+------------------------------------------------------------------+
        //| Fires when a new bar opens                                       |
        //+------------------------------------------------------------------+
        private void OnBarOpened(SymbolData data)
        {
            var engine = data.Engine;
            int lastClosedIdx = data.Bars.Count - 2;

            // Structural minimum only: enough bars for the high/low loops.
            // (MQL5 evaluates with whatever history exists; no warmup gate.)
            if (lastClosedIdx < Math.Max(engine.BreakoutBars, engine.StopLossBars - 1))
                return;

            var lastClosedTime = data.Bars.OpenTimes[lastClosedIdx];
            if (lastClosedTime == data.LastClosedCandleTime)
                return;
            data.LastClosedCandleTime = lastClosedTime;

            int positionCount = GetPositionCount(engine, data.Name);

            if ((engine.AllowMultiplePositions && positionCount < engine.MaxPositions) ||
                (!engine.AllowMultiplePositions && positionCount == 0))
            {
                if (engine.Enabled && !IsPortfolioBlocked())
                    CheckForEntry(data, lastClosedIdx);
            }

            if (positionCount > 0)
            {
                ManagePositions(data, lastClosedIdx);
            }
        }


        //+------------------------------------------------------------------+
        //| Entry logic                                                      |
        //+------------------------------------------------------------------+
        private void CheckForEntry(SymbolData data, int lastClosedIdx)
        {
            var bars = data.Bars;
            var symbol = data.Symbol;

            double highestHigh = bars.HighPrices[lastClosedIdx - 1];
            for (int i = 2; i <= data.Engine.BreakoutBars; i++)
                highestHigh = Math.Max(highestHigh, bars.HighPrices[lastClosedIdx - i]);

            double confirmedClose = bars.ClosePrices[lastClosedIdx];
            double confirmedEma = data.Ema.Result[lastClosedIdx];
            if (double.IsNaN(confirmedEma))
                return;

            Print("{0}: Close={1}, HighestHigh={2}, EMA={3}",
                  data.Name, confirmedClose, highestHigh, confirmedEma);

            bool entryCondition = (confirmedClose > highestHigh) && (confirmedClose > confirmedEma);
            if (!entryCondition)
                return;

            double stopLoss = CalculateStopLoss(data, lastClosedIdx);
            if (stopLoss <= 0)
            {
                Print("Invalid stop loss for {0}", data.Name);
                return;
            }

            double currentPrice = symbol.Ask;
            if (currentPrice <= stopLoss)
            {
                Print("Current price already below SL for {0}", data.Name);
                return;
            }

            // MQL5 sizes off the confirmed close (not the live ask).
            double volumeInUnits = CalculatePositionSize(data, confirmedClose, stopLoss);
            if (volumeInUnits <= 0)
            {
                Print("Position size rounded to 0 for {0}. Risk too small for min volume.", data.Name);
                return;
            }

            // Stop distance in the broker's own pips (drives the live SL).
            double stopLossPips = (currentPrice - stopLoss) / symbol.PipSize;

            Print("Placing BUY {0}: VolumeUnits={1}, Entry~{2}, SL={3} ({4} pips)",
                  data.Name, volumeInUnits, confirmedClose, stopLoss, stopLossPips);

            var result = ExecuteMarketOrder(
                TradeType.Buy,
                data.Name,
                volumeInUnits,
                data.Engine.Label,
                stopLossPips,
                null);

            if (!result.IsSuccessful)
                Print("Trade failed for {0}: {1}", data.Name, result.Error);
        }


        //+------------------------------------------------------------------+
        //| Stop loss = lowest low of the last StopLossBars bars             |
        //+------------------------------------------------------------------+
        private double CalculateStopLoss(SymbolData data, int lastClosedIdx)
        {
            var bars = data.Bars;
            double lowestLow = bars.LowPrices[lastClosedIdx];
            for (int i = 1; i < data.Engine.StopLossBars; i++)
                lowestLow = Math.Min(lowestLow, bars.LowPrices[lastClosedIdx - i]);
            return lowestLow;
        }


        //+------------------------------------------------------------------+
        //| CORRECTED: Risk-based position sizing using PipValue             |
        //+------------------------------------------------------------------+
        private double CalculatePositionSize(SymbolData data, double entryPrice, double stopLoss)
        {
            var symbol = data.Symbol;

            if (stopLoss >= entryPrice) return 0;

            double riskAmount = Account.Balance * (data.Engine.RiskPerTrade / 100.0);
            if (riskAmount <= 0) return 0;

            double pipSize = symbol.PipSize;
            double pipValue = symbol.PipValue;

            if (pipSize <= 0 || pipValue <= 0)
            {
                Print("Invalid pip size or pip value for {0}: PipSize={1}, PipValue={2}",
                      symbol.Name, pipSize, pipValue);
                return 0;
            }

            double stopLossPips = (entryPrice - stopLoss) / pipSize;
            if (stopLossPips <= 0) return 0;

            // Core formula: risk amount / (stop distance in pips * value per pip per unit)
            double rawVolume = riskAmount / (stopLossPips * pipValue);

            // Safety cap: never allow volume beyond the symbol's max.
            double maxAllowed = symbol.VolumeInUnitsMax;
            if (rawVolume > maxAllowed)
            {
                Print("WARNING: Raw volume {0:F0} exceeds max {1:F0} for {2}. Capping.",
                      rawVolume, maxAllowed, symbol.Name);
                rawVolume = maxAllowed;
            }

            // MQL5-exact: floor to step, then force into [min, max].
            // Undersized results clamp UP to the minimum (trade min size),
            // they are never rejected here.
            double step = symbol.VolumeInUnitsStep;
            double volumeInUnits = Math.Floor(rawVolume / step) * step;
            volumeInUnits = Math.Max(symbol.VolumeInUnitsMin, Math.Min(symbol.VolumeInUnitsMax, volumeInUnits));

            Print("Sizing {0}: Balance={1:F2}, Risk={2:F2}, SL={3:F1} pips, " +
                  "PipValue={4:F5}, RawVol={5:F0}, FinalVol={6:F0}",
                  symbol.Name, Account.Balance, riskAmount, stopLossPips,
                  pipValue, rawVolume, volumeInUnits);

            return volumeInUnits;
        }


        //+------------------------------------------------------------------+
        //| Trail the stop loss up as new bars close                         |
        //+------------------------------------------------------------------+
        private void ManagePositions(SymbolData data, int lastClosedIdx)
        {
            double newStopLoss = CalculateStopLoss(data, lastClosedIdx);

            foreach (var pos in Positions)
            {
                if (pos.SymbolName != data.Name) continue;
                if (pos.Label != data.Engine.Label) continue;
                if (pos.TradeType != TradeType.Buy) continue;

                double currentSL = pos.StopLoss ?? 0.0;
                if (newStopLoss > currentSL)
                    pos.ModifyStopLossPrice(newStopLoss);
            }
        }


        //+------------------------------------------------------------------+
        //| Position counter                                                 |
        //+------------------------------------------------------------------+
        private int GetPositionCount(CryptoEngine engine, string symbolName)
        {
            return Positions.Count(p => p.SymbolName == symbolName && p.Label == engine.Label);
        }

        // =====================================================================
        // IVB STRATEGY - LOGIC
        // =====================================================================

        // =====================================================================
        // STARTUP
        // =====================================================================
        private void IvbStart()
        {
            _ivbConfigOk = false;

            if (IvbAtrPeriod < 1 || AtrShortPeriod < 1 || AtrLongPeriod < 1)
            {
                Print("Error: ATR periods must be >= 1");
                return;
            }

            if (!TryParseHM(EntryTime, out _entryHour, out _entryMin))
            {
                Print("Error: Invalid Entry_Time format. Use HH:MM");
                return;
            }
            if (!TryParseHM(MaxEntryTime, out _maxEntryHour, out _maxEntryMin))
            {
                Print("Error: Invalid Max_Entry_Time format. Use HH:MM");
                return;
            }
            if (!TryParseHM(ExitTime, out _exitHour, out _exitMin))
            {
                Print("Error: Invalid Exit_Time format. Use HH:MM");
                return;
            }

            int entryMins = _entryHour * 60 + _entryMin;
            int maxEntryMins = _maxEntryHour * 60 + _maxEntryMin;
            int exitMins = _exitHour * 60 + _exitMin;

            if (entryMins >= maxEntryMins)
            {
                Print("Error: Entry_Time must be earlier than Max_Entry_Time");
                return;
            }
            if (maxEntryMins >= exitMins)
            {
                Print("Error: Max_Entry_Time must be earlier than Exit_Time");
                return;
            }

            _dailyBars = MarketData.GetBars(TimeFrame.Daily, SymbolName);
            WarmUpBars(_dailyBars, Math.Max(IvbAtrPeriod, Math.Max(AtrShortPeriod, AtrLongPeriod)) * 10 + 5, "IVB daily bars " + SymbolName);
            _m1Bars = MarketData.GetBars(TimeFrame.Minute, SymbolName);
            _confirmBars = MarketData.GetBars(ConfirmationTimeframe, SymbolName);

            ResetDailyState();

            Print("Intraday Volatility Breakout EA initialized (cTrader port v1.00)");
            Print($"ATR Period: {IvbAtrPeriod} | Multiplier: {AtrMultiplier} | Stop Multiplier: {StopAtrMultiplier}");
            Print($"Regime: Short({AtrShortPeriod}) vs Long({AtrLongPeriod}) | Factor: {AtrRegimeFactor}");
            Print($"Direction: {DirectionToString()} | Reverse: {(ReverseMode ? "On" : "Off")}");
            Print($"Hours: {EntryTime} - {MaxEntryTime} | Exit: {ExitTime} | Shift: {(HoursShift >= 0 ? "+" : "")}{HoursShift}h");
            Print($"Confirmation: {(UseCandleClose ? $"Candle Close ({ConfirmationTimeframe})" : "Immediate Touch")}");
            Print($"Risk: {FixedRiskAmount} fixed per trade{(MaxProfitAmount > 0 ? $" | Max profit cap: {MaxProfitAmount}" : "")}");

            _ivbConfigOk = true;
        }


        // =====================================================================
        // MAIN LOOP (mirrors MQL5 OnTick order)
        // =====================================================================
        private void IvbTick()
        {
            if (!_ivbConfigOk)
                return;

            // MQL5-exact: PositionSelect(_Symbol) matches ANY position on the
            // symbol (not just ours). Entries stay blocked while one exists.
            Position symPos = null;
            foreach (var pos in Positions)
            {
                if (pos.SymbolName == SymbolName)
                {
                    symPos = pos;
                    break;
                }
            }

            if (symPos != null)
            {
                if (ShouldCloseOwn(symPos))
                {
                    CloseAllOwn();
                    return;
                }
                if (IsOwnPosition(symPos) && MaxProfitAmount > 0 && symPos.NetProfit >= MaxProfitAmount)
                {
                    Print($"{StratTime():HH:mm:ss} Profit cap hit on position {symPos.Id}: {symPos.NetProfit:F2} >= {MaxProfitAmount:F2}. Closing.");
                    try { symPos.Close(); }
                    catch (Exception ex) { Print($"Profit-cap close failed on position {symPos.Id}: {ex.Message}"); }
                    return;
                }
                return;
            }

            if (UseCandleClose)
            {
                if (_confirmBars.Count < 3)
                    return;
                var barTime = _confirmBars.OpenTimes[_confirmBars.Count - 1];
                if (barTime == _lastConfirmBar)
                    return;
                _lastConfirmBar = barTime;
            }

            var today = StratTime().Date;
            if (today != _trackDate)
            {
                _trackDate = today;
                ResetDailyState();
                Print("New trading day detected");
            }

            if (!_levelsCalculated && IsAtOrPast(_entryHour, _entryMin))
            {
                if (CalculateLevels())
                {
                    _levelsCalculated = true;
                    _setupReady = true;
                    PrintLevels();
                }
            }

            if (!_setupReady || _tradeTaken || !_levelsCalculated)
                return;

            if (!IsInEntryWindow())
                return;

            if (!PassesRegimeFilter())
                return;

            EvaluateSignals();
        }


        // =====================================================================
        // LEVELS (once per day at/after entry time, from the M1 bar open)
        // =====================================================================
        private bool CalculateLevels()
        {
            if (_dailyBars.Count < Math.Max(IvbAtrPeriod, AtrLongPeriod) + 2)
            {
                Print("Error: not enough daily history for ATR");
                return false;
            }

            var atr = WilderAtr(_dailyBars, IvbAtrPeriod, _dailyBars.Count - 2);
            if (!atr.HasValue || atr.Value <= 0)
            {
                Print("Error: failed to read daily ATR");
                return false;
            }
            _atrValue = atr.Value;

            var entryDt = StratTime().Date.AddHours(_entryHour).AddMinutes(_entryMin);
            int idx = -1;
            for (int i = _m1Bars.Count - 1; i >= 0; i--)
            {
                if (_m1Bars.OpenTimes[i] <= entryDt)
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0)
            {
                Print("Error: could not locate M1 bar at entry time");
                return false;
            }

            _entryOpenPrice = _m1Bars[idx].Open;
            if (_entryOpenPrice <= 0)
            {
                Print("Error: invalid open price at entry time");
                return false;
            }

            _upperLevel = _entryOpenPrice + AtrMultiplier * _atrValue;
            _lowerLevel = _entryOpenPrice - AtrMultiplier * _atrValue;
            _stopDistance = StopAtrMultiplier * _atrValue;
            return true;
        }


        // =====================================================================
        // REGIME FILTER (short vs long daily ATR, shift 1)
        // =====================================================================
        private bool EnsureRegimeCache()
        {
            if (_dailyBars.Count == _cachedDailyCount)
                return true;
            var s = WilderAtr(_dailyBars, AtrShortPeriod, _dailyBars.Count - 2);
            var l = WilderAtr(_dailyBars, AtrLongPeriod, _dailyBars.Count - 2);
            if (!s.HasValue || !l.HasValue || l.Value <= 0)
                return false;
            _cachedShortAtr = s.Value;
            _cachedLongAtr = l.Value;
            _cachedDailyCount = _dailyBars.Count;
            return true;
        }


        private bool PassesRegimeFilter()
        {
            if (!EnsureRegimeCache())
                return false;
            double threshold = _cachedLongAtr * AtrRegimeFactor;
            if (RegimeFilterMode == IvbRegimeMode.LowVolatility)
                return _cachedShortAtr < threshold;
            return _cachedShortAtr > threshold;
        }


        // =====================================================================
        // SIGNALS (breakout follow vs reverse fade)
        // =====================================================================
        private void EvaluateSignals()
        {
            if (!EnableIvbStrategy || IsPortfolioBlocked())
                return;
            double price = GetSignalPrice();
            if (double.IsNaN(price) || price <= 0)
                return;

            bool upperHit = price >= _upperLevel;
            bool lowerHit = price <= _lowerLevel;

            if (ReverseMode)
                EvaluateReverseSignals(upperHit, lowerHit);
            else
                EvaluateBreakoutSignals(upperHit, lowerHit);
        }


        private void EvaluateBreakoutSignals(bool upperHit, bool lowerHit)
        {
            if (upperHit && (TradeDirection == IvbTradeDirection.Both || TradeDirection == IvbTradeDirection.LongOnly))
                OpenLong("Breakout Long");

            if (lowerHit && (TradeDirection == IvbTradeDirection.Both || TradeDirection == IvbTradeDirection.ShortOnly))
                OpenShort("Breakout Short");
        }


        private void EvaluateReverseSignals(bool upperHit, bool lowerHit)
        {
            if (upperHit && (TradeDirection == IvbTradeDirection.Both || TradeDirection == IvbTradeDirection.ShortOnly))
                OpenShort("Fade Short");

            if (lowerHit && (TradeDirection == IvbTradeDirection.Both || TradeDirection == IvbTradeDirection.LongOnly))
                OpenLong("Fade Long");
        }


        private double GetSignalPrice()
        {
            if (UseCandleClose)
            {
                if (_confirmBars.Count < 3)
                    return double.NaN;
                return _confirmBars[_confirmBars.Count - 2].Close;
            }
            return (Symbol.Bid + Symbol.Ask) / 2.0;
        }


        // =====================================================================
        // ORDER PLACEMENT (SL only, no TP Ã¢â‚¬â€ v1 MQL5 passes tp=0)
        // =====================================================================
        private void OpenLong(string comment)
        {
            double ask = Symbol.Ask;
            double sl = ask - _stopDistance;
            double units = CalculateUnits(_stopDistance);

            if (units <= 0)
            {
                Print("Long skipped: position size is zero");
                return;
            }

            var result = ExecuteMarketOrder(TradeType.Buy, SymbolName, units, BuildLabel("B"));

            if (!result.IsSuccessful || result.Position == null)
            {
                Print($"Long order failed: {(result.Error.HasValue ? result.Error.Value.ToString() : "broker rejected order")}");
                return;
            }

            // MQL5-exact: flag on fill; unset if attach fails (rejected-order equivalent).
            _tradeTaken = true;

            try
            {
                result.Position.ModifyStopLossPrice(sl);
            }
            catch (Exception ex)
            {
                Print($"Long SL attach failed: {ex.Message}. Closing position.");
                try { result.Position.Close(); }
                catch { }
                _tradeTaken = false;
                return;
            }

            Print($"Long opened @ {ask} | Units: {units} | SL: {sl} | {comment}");
        }


        private void OpenShort(string comment)
        {
            double bid = Symbol.Bid;
            double sl = bid + _stopDistance;
            double units = CalculateUnits(_stopDistance);

            if (units <= 0)
            {
                Print("Short skipped: position size is zero");
                return;
            }

            var result = ExecuteMarketOrder(TradeType.Sell, SymbolName, units, BuildLabel("S"));

            if (!result.IsSuccessful || result.Position == null)
            {
                Print($"Short order failed: {(result.Error.HasValue ? result.Error.Value.ToString() : "broker rejected order")}");
                return;
            }

            _tradeTaken = true;

            try
            {
                result.Position.ModifyStopLossPrice(sl);
            }
            catch (Exception ex)
            {
                Print($"Short SL attach failed: {ex.Message}. Closing position.");
                try { result.Position.Close(); }
                catch { }
                _tradeTaken = false;
                return;
            }

            Print($"Short opened @ {bid} | Units: {units} | SL: {sl} | {comment}");
        }


        // v1 lot math exactly: no 2dp rounding, no guards (degenerate inputs
        // flow through double arithmetic and clamp to min/max, like MT5).
        private double CalculateUnits(double slDistance)
        {
            double tickValue = Symbol.TickValue;
            double tickSize = Symbol.TickSize;
            double lotSize = Symbol.LotSize;

            if (lotSize <= 0)
                return 0;

            double minLot = Symbol.VolumeInUnitsMin / lotSize;
            double maxLot = Symbol.VolumeInUnitsMax / lotSize;
            double lotStep = Symbol.VolumeInUnitsStep / lotSize;
            if (lotStep <= 0)
                lotStep = 0.01;

            double lots = (FixedRiskAmount / slDistance) * (tickSize / tickValue);

            lots = Math.Floor(lots / lotStep) * lotStep;
            lots = Math.Max(lots, minLot);
            lots = Math.Min(lots, maxLot);

            double units = lots * lotSize;
            double step = Symbol.VolumeInUnitsStep;
            if (step > 0)
                units = Math.Floor(units / step) * step;

            return units;
        }


        // =====================================================================
        // OWN-POSITION BOOKKEEPING (magic number -> label prefix)
        // =====================================================================
        private string IvbPrefix()
        {
            return string.IsNullOrEmpty(IvbLabelPrefix) ? "IVB_" : IvbLabelPrefix.Trim();
        }


        private string BuildLabel(string side)
        {
            return IvbPrefix() + side + "_" + Server.Time.ToString("yyyyMMddHHmmss");
        }


        private bool IsOwnPosition(Position pos)
        {
            return pos.SymbolName == SymbolName && pos.Label != null &&
                   pos.Label.StartsWith(IvbPrefix(), StringComparison.Ordinal);
        }


        private List<Position> OwnPositions()
        {
            var list = new List<Position>();
            foreach (var pos in Positions)
                if (IsOwnPosition(pos))
                    list.Add(pos);
            return list;
        }


        private void CloseAllOwn()
        {
            foreach (var pos in OwnPositions())
            {
                try
                {
                    pos.Close();
                    Print($"Position closed: #{pos.Id}");
                }
                catch (Exception ex)
                {
                    Print($"Close failed on position {pos.Id}: {ex.Message}");
                }
            }
        }


        private bool ShouldCloseOwn(Position pos)
        {
            // Foreign positions on the chart symbol block IVB entries by design
            // (MQL5-exact), but only IVB's own positions are announced here.
            bool own = IsOwnPosition(pos);
            var entryDate = pos.EntryTime.AddHours(HoursShift).Date;
            var stratNow = StratTime();
            if (entryDate != stratNow.Date)
            {
                if (own) Print("Stale position from previous day detected");
                return true;
            }

            int nowMins = stratNow.Hour * 60 + stratNow.Minute;
            int exitMins = _exitHour * 60 + _exitMin;
            if (nowMins >= exitMins)
            {
                if (own) Print("Exit time reached");
                return true;
            }
            return false;
        }


        // =====================================================================
        // WILDER ATR (identical smoothing to MQL5 iATR, full history seed)
        // =====================================================================
        private double TrueRange(Bars bars, int i)
        {
            double prevClose = bars[i - 1].Close;
            return Math.Max(bars[i].High - bars[i].Low,
                Math.Max(Math.Abs(bars[i].High - prevClose), Math.Abs(bars[i].Low - prevClose)));
        }


        private double? WilderAtr(Bars bars, int period, int lastIdx)
        {
            if (period < 1 || lastIdx >= bars.Count)
                return null;
            int first = 1;
            if (lastIdx - first + 1 < period)
                return null;

            double sum = 0;
            int n = 0;
            double atr = 0;
            for (int i = first; i <= lastIdx; i++)
            {
                double tr = TrueRange(bars, i);
                if (n < period)
                {
                    sum += tr;
                    n++;
                    if (n == period)
                        atr = sum / period;
                }
                else
                {
                    atr = (atr * (period - 1) + tr) / period;
                }
            }
            return atr;
        }


        // =====================================================================
        // TIME / DAY HELPERS
        // =====================================================================
        private void ResetDailyState()
        {
            _setupReady = false;
            _levelsCalculated = false;
            _tradeTaken = false;
            _entryOpenPrice = 0;
        }


        // Strategy clock = server clock + shift. All session logic runs on
        // this clock, so GMT+3-calibrated defaults work on any server
        // (e.g. shift +3 on a UTC server).
        private DateTime StratTime()
        {
            return Server.Time.AddHours(HoursShift);
        }


        private bool IsAtOrPast(int hour, int minute)
        {
            var now = StratTime();
            return now.Hour * 60 + now.Minute >= hour * 60 + minute;
        }


        private bool IsInEntryWindow()
        {
            var now = StratTime();
            int t = now.Hour * 60 + now.Minute;
            return t >= _entryHour * 60 + _entryMin && t < _maxEntryHour * 60 + _maxEntryMin;
        }


        private bool TryParseHM(string s, out int hour, out int minute)
        {
            hour = 0;
            minute = 0;
            DateTime dt;
            if (!DateTime.TryParseExact(s.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                return false;
            hour = dt.Hour;
            minute = dt.Minute;
            return hour >= 0 && hour <= 23 && minute >= 0 && minute <= 59;
        }


        private void PrintLevels()
        {
            Print($"Levels calculated | Open: {_entryOpenPrice} | Upper: {_upperLevel} | Lower: {_lowerLevel} | Stop: {_stopDistance}");
            if (ReverseMode)
                Print("Reverse Mode active - signals will be faded");
        }


        private string DirectionToString()
        {
            switch (TradeDirection)
            {
                case IvbTradeDirection.Both: return "Both";
                case IvbTradeDirection.LongOnly: return "Long Only";
                case IvbTradeDirection.ShortOnly: return "Short Only";
                default: return "Unknown";
            }
        }


        // =====================================================================
        // ORB STRATEGY - LOGIC
        // =====================================================================
        // Port of the verified tick-driven adapter from OrbVerifyBotNAS100 (the
        // build that reproduced python/orb_tick_bt.py trade-for-trade on the
        // NAS100 campaign). The pure strategy core lives in OrbStrategy.cs,
        // copied byte-identical from that build; this region is its cTrader
        // adapter, with these deliberate portfolio adaptations:
        //  - every position/order this strategy touches is matched by its own
        //    label prefix, never "all positions" (the verify build was the
        //    only strategy on the account; this one is not)
        //  - new entries obey the Portfolio Guard exactly like IVB/CryptoEdge
        //  - session-end and day-start flattens close ORB positions only
        // =====================================================================
        private string OrbLabelPrefixValue()
        {
            return string.IsNullOrEmpty(OrbLabelPrefix) ? "ORB_" : OrbLabelPrefix.Trim();
        }


        private bool IsOwnOrbPosition(Position pos)
        {
            return pos.Label != null &&
                   pos.Label.StartsWith(OrbLabelPrefixValue(), StringComparison.Ordinal);
        }


        private List<Position> OwnOrbPositions()
        {
            var list = new List<Position>();
            foreach (var pos in Positions)
                if (IsOwnOrbPosition(pos))
                    list.Add(pos);
            return list;
        }


        private void OrbStart()
        {
            // Zero-guards only, for the case where a parameter arrives unset,
            // mirroring the verify build (its config-1 defaults were GBPJPY;
            // these are the NAS100 rr2/brk3 finalist).
            if (OrbRangeMinutes == 0) OrbRangeMinutes = 120;
            if (OrbBrokerUtcOffsetHours == 0) OrbBrokerUtcOffsetHours = 3;
            if (OrbFixedRisk == 0) OrbFixedRisk = 100;
            if (OrbMaxLots == 0) OrbMaxLots = 10;

            _orbCore = new Orb.Core.OrbStrategy
            {
                SessionStart = new TimeSpan(OrbSessionStartHour, OrbSessionStartMinute, 0),
                SessionEnd = new TimeSpan(OrbSessionEndHour, OrbSessionEndMinute, 0),
                RangeMinutes = OrbRangeMinutes,
                TradeLongs = OrbTradeLongs,
                TradeShorts = OrbTradeShorts,
                BufferPips = OrbBufferPips,
                // The Python "point" is one tick on both traded symbols; read it
                // from the platform rather than naming one symbol's number.
                PointSize = Symbol.TickSize,
                UseTakeProfit = OrbRrTarget > 0,
                RrTarget = OrbRrTarget > 0 ? OrbRrTarget : 1.0,
                TrendDays = OrbTrendDays,
                TrendThresholdPct = OrbTrendThresholdPct,
            };
            _orbBrokerOffset = TimeSpan.FromHours(OrbBrokerUtcOffsetHours);
            Positions.Closed += OrbOnPositionClosed;
            Positions.Opened += OrbOnPositionOpened;
            OrbResetRange();

            // SESSION CLOCK PROVENANCE. The window is defined on the broker clock,
            // which the tick export showed to be a fixed UTC+3 (it lines up with
            // MT5 bars at +180 minutes either side of EU DST). The session is
            // derived from TimeInUtc, NOT Server.Time (whose meaning depends on
            // the TimeZone property). This line proves it on every start.
            Print("ORB | CLOCK | Server.Time {0:yyyy-MM-dd HH:mm:ss} | Server.TimeInUtc {1:yyyy-MM-dd HH:mm:ss} | differ by {2}h | ORB session clock = TimeInUtc + {3}h = {4:yyyy-MM-dd HH:mm:ss}",
                  Server.Time, Server.TimeInUtc,
                  (Server.Time - Server.TimeInUtc).TotalHours, OrbBrokerUtcOffsetHours,
                  Server.TimeInUtc + _orbBrokerOffset);
            Print("ORB(tick) v4 port | fill-tick SL/TP scan | entry-day R booking | arm-on-first-tick | session-end order expiry | out-of-session 0R booking");
            Print("ORB(tick) | range {0}m {1:00}:{2:00}->{3:00}:{4:00} | L{5} S{6} | buf {7}pts | tp {8}R | trend {9}d/{10:0.00}% | breaker {11} | offset +{12}h | tickSize {13}",
                OrbRangeMinutes, OrbSessionStartHour, OrbSessionStartMinute, OrbSessionEndHour,
                OrbSessionEndMinute, OrbTradeLongs, OrbTradeShorts, OrbBufferPips, OrbRrTarget,
                OrbTrendDays, OrbTrendThresholdPct, OrbMaxConsecLosses, OrbBrokerUtcOffsetHours, Symbol.TickSize);
        }


        private void OrbTick()
        {
            if (!EnableOrbStrategy || _orbCore == null)
                return;

            var local = Server.TimeInUtc + _orbBrokerOffset;

            // Day rollover first: this uses the PREVIOUS day's last seen bid,
            // before we overwrite it with today's first tick. Mirrors python's
            // _day_close + _sides_for.
            if (_orbCore.RollDay(local, _orbTodayWindowTicks))
            {
                // Safety: close any ORB position carried from the prior broker
                // day. Python always exits at EOD; carrying happens only when the
                // tick stream has a gap after session end (no OnTick between
                // session end and the next data day), so the session-end flatten
                // never fired. Data-gap artifact, not strategy behaviour. ORB
                // positions only - never the other strategies' positions.
                int carried = OwnOrbPositions().Count;
                if (carried > 0)
                    OrbFlatten();
                if (_orbTodayWindowTicks) _orbDayR.Add(_orbTodayR);
                _orbTodayR = 0.0;
                _orbTodayWindowTicks = false;
                _orbPlannedRiskToday = 0.0;
                Print("ORB DAY | {0:yyyy-MM-dd} | trend {1} (closes {2}) | streak {3} | L{4} S{5}",
                      local, _orbCore.LastTrendNote, _orbCore.CloseCount, OrbLosingStreak(),
                      _orbCore.AllowLong, _orbCore.AllowShort);
                if (carried > 0)
                    Print("ORB DAY-START FLATTEN | {0:yyyy-MM-dd} | closed {1} ORB position(s) carried from prior day",
                          local, carried);
            }
            _orbCore.NoteLastBid(Symbol.Bid);

            int m = local.Hour * 60 + local.Minute;
            int startM = OrbSessionStartHour * 60 + OrbSessionStartMinute;
            int endM = OrbSessionEndHour * 60 + OrbSessionEndMinute;

            // Python's walk evaluates SL (first), then TP, on every session tick,
            // starting on the fill tick itself. Measured: this platform's
            // Positions.Opened event does not reliably reach the backtest and
            // protections attached to a pending order are dropped when the fill
            // starts already past the target (2024-07-08 gap fill), so this scan
            // reproduces the walk directly from the tick being processed.
            // Session bounds only: ticks at/after endM are outside python's walk.
            // The scan filters to ORB-labelled positions internally and never
            // touches the other strategies' positions.
            if (Positions.Count > 0 && m < endM)
                OrbScanProtectionExits();

            // Session end: flatten once per minute, not per tick.
            if (m != _orbLastMinuteSeen)
            {
                _orbLastMinuteSeen = m;
                OrbOnMinute(local, m);
            }

            if (m >= startM && m < startM + OrbRangeMinutes)
            {
                double bid = Symbol.Bid;
                if (_orbRangeTicks == 0) { _orbHi = bid; _orbLo = bid; _orbFirstWindowMinute = m; }
                else { if (bid > _orbHi) _orbHi = bid; if (bid < _orbLo) _orbLo = bid; }
                _orbRangeTicks++;
                _orbTodayWindowTicks = true;
            }
        }


        private void OrbOnMinute(DateTime local, int m)
        {
            int startM = OrbSessionStartHour * 60 + OrbSessionStartMinute;
            int endM = OrbSessionEndHour * 60 + OrbSessionEndMinute;

            if (endM > startM && m >= endM)
            {
                OrbFlatten();
                OrbResetRange();
                return;
            }

            if (m < startM) { OrbResetRange(); return; }

            if (m >= startM + OrbRangeMinutes && !_orbArmed)
            {
                if (_orbRangeTicks <= 0) { OrbResetRange(); return; }

                // ARM ON THE FIRST TICK AT/PAST THE WINDOW, not on one exact
                // minute. Python's walk begins at the first tick with md >=
                // window end and can fill only from that tick onwards, so the
                // first tick at/after the window IS the arm moment - whatever
                // minute it lands in. Requiring m == end exactly skipped whole
                // days whenever the feed had no print in that single minute
                // (measured 2018-01-05 in the verify campaign).
                int missed = _orbFirstWindowMinute - startM;
                if (missed >= OrbWindowStartToleranceMin)
                {
                    Print("ORB RANGE INCOMPLETE | day {0:yyyy-MM-dd} | first tick {1} min after the window opened (limit {2}) | ticks {3} | NO ORDER PLACED",
                          local, missed, OrbWindowStartToleranceMin, _orbRangeTicks);
                    OrbResetRange();
                    return;
                }

                _orbArmed = true;
                bool breakerOk = OrbBreakerAllows();
                if (!breakerOk)
                    Print("ORB BREAKER | day {0:yyyy-MM-dd} | {1} losing days in a row | NO ORDERS",
                          local, OrbLosingStreak());

                // Portfolio guard: the same entry gate the other strategies
                // obey. The day stays decided either way - arm-once semantics.
                bool guardOk = !IsPortfolioBlocked();
                if (!guardOk)
                    Print("ORB GUARD | day {0:yyyy-MM-dd} | portfolio guard blocks new entries (positions {1}, max {2}, daily realized {3:F2}) | NO ORDERS",
                          local, CountPortfolioPositions(), MaxCombinedPositions, _portfolioDailyRealized);

                double rangeHigh = _orbHi, rangeLow = _orbLo;
                OrbCancelPending();

                bool allowL = breakerOk && guardOk && OrbTradeLongs && _orbCore.AllowLong;
                bool allowS = breakerOk && guardOk && OrbTradeShorts && _orbCore.AllowShort;
                if (breakerOk && guardOk && !allowL && !allowS)
                    Print("ORB TREND | day {0:yyyy-MM-dd} | {1} | dead band - no side",
                          local, _orbCore.LastTrendNote);
                if (allowL) OrbPlaceSide(true, local, rangeHigh, rangeLow);
                if (allowS) OrbPlaceSide(false, local, rangeHigh, rangeLow);
                Print("ORB RANGE done | day {0:yyyy-MM-dd} | ticks {1} | high {2:F3} low {3:F3} | first tick +{4}m | trend {5} | breaker {6} | guard {7}",
                      local, _orbRangeTicks, rangeHigh, rangeLow, missed, _orbCore.LastTrendNote,
                      breakerOk ? "ok" : "SKIP", guardOk ? "ok" : "BLOCKED");
            }
        }


        private int OrbLosingStreak()
        {
            int streak = 0;
            for (int i = _orbDayR.Count - 1; i >= 0; i--)
            {
                if (_orbDayR[i] < 0.0) streak++;
                else break;            // a win or an exact flat day resets, like python's _breaker
            }
            return streak;
        }


        private bool OrbBreakerAllows()
        {
            int n = OrbMaxConsecLosses;
            if (n <= 0) return true;
            return OrbLosingStreak() < n;
        }


        // Same-tick exit check at fill, exactly as python/orb_tick_bt.py's walks
        // do: the walk's exit loop starts ON THE FILL TICK and checks SL first,
        // then TP. Measured 2024-07-08 on the verify build: a SellStop filled at
        // bid 20255.6 (a 90-point gap tick) with the order's tp already to the
        // good - this platform attached SL but DROPPED the TP at such a fill
        // (position.TakeProfit stayed null for the position's whole life), the
        // position ran on and stopped out 31 minutes later for -468.22 where
        // python TP-exited on the fill tick for -7.79. The per-tick scan
        // (OrbScanProtectionExits) carries the real mechanism (event-independent,
        // memory levels); this handler is a same-tick second line of defence in
        // case the platform delivers Opened events where the scan cannot run.
        // Comparisons run on python's own grid, rounded to 0.001 exactly like
        // np.rint(price*1000) in the engine, so an exact touch is a hit.
        private void OrbOnPositionOpened(PositionOpenedEventArgs args)
        {
            var p = args.Position;
            if (p == null || !IsOwnOrbPosition(p))
                return;
            bool isLong = p.TradeType == TradeType.Buy;
            double sl = p.StopLoss ?? 0.0;
            double tp = p.TakeProfit ?? 0.0;
            long bidPts = (long)Math.Round(Symbol.Bid * 1000.0);
            long askPts = (long)Math.Round(Symbol.Ask * 1000.0);
            long slPts = sl > 0 ? (long)Math.Round(sl * 1000.0) : 0;
            long tpPts = tp > 0 ? (long)Math.Round(tp * 1000.0) : 0;
            bool hit;
            if (isLong)
                hit = (slPts > 0 && bidPts <= slPts) || (tpPts > 0 && bidPts >= tpPts);
            else
                hit = (slPts > 0 && askPts >= slPts) || (tpPts > 0 && askPts <= tpPts);
            if (!hit)
                return;
            Print("ORB GAP-FILL EXIT | {0} opened {1:F3} sl {2:F3} tp {3:F3} | bid {4:F3} ask {5:F3} past protection at fill | closing same tick (python fill-tick rule)",
                  p.Label, p.EntryPrice, sl, tp, Symbol.Bid, Symbol.Ask);
            ClosePosition(p);
        }


        // Per-tick python-walk scan. For every open ORB position, on the tick
        // being processed:
        //
        //   long  - bid <= stop loss -> close (exit at that bid); otherwise
        //           bid >= take profit -> close (exit at that bid)
        //   short - ask >= stop loss -> close (exit at that ask); otherwise
        //           ask <= take profit -> close (exit at that ask)
        //
        // SL is checked before TP on the same tick, exactly like
        // _walk_long/_walk_short, whose exit loop starts ON THE FILL TICK.
        // Targets come from the levels the arm placed (_orbLongSl/_orbLongTp/
        // etc.) when present - measured 2024-07-08, the platform kept SL but
        // dropped TP on a gap fill, so the position's own TakeProfit was null
        // while python exited on the target. On continuous data this only ever
        // repeats what the attached protections already did (same tick, same
        // price).
        private void OrbScanProtectionExits()
        {
            foreach (var p in Positions)
            {
                if (!IsOwnOrbPosition(p))
                    continue;
                double sl, tp;
                if (p.TradeType == TradeType.Buy) { sl = _orbLongSl > 0 ? _orbLongSl : (p.StopLoss ?? 0.0); tp = _orbLongTp > 0 ? _orbLongTp : (p.TakeProfit ?? 0.0); }
                else { sl = _orbShortSl > 0 ? _orbShortSl : (p.StopLoss ?? 0.0); tp = _orbShortTp > 0 ? _orbShortTp : (p.TakeProfit ?? 0.0); }
                long bidPts = (long)Math.Round(Symbol.Bid * 1000.0);
                long askPts = (long)Math.Round(Symbol.Ask * 1000.0);
                bool hit;
                if (p.TradeType == TradeType.Buy)
                {
                    hit = (sl > 0 && bidPts <= (long)Math.Round(sl * 1000.0))
                          || (tp > 0 && bidPts >= (long)Math.Round(tp * 1000.0));
                }
                else
                {
                    hit = (sl > 0 && askPts >= (long)Math.Round(sl * 1000.0))
                          || (tp > 0 && askPts <= (long)Math.Round(tp * 1000.0));
                }
                if (!hit)
                    continue;
                Print("ORB TICK-SCAN EXIT | {0} open {1:F3} sl {2:F3} tp {3} | bid {4:F3} ask {5:F3} | closing same tick (python walk rule)",
                      p.Label, p.EntryPrice, sl,
                      tp > 0 ? tp.ToString("F3") : "-", Symbol.Bid, Symbol.Ask);
                ClosePosition(p);
            }
        }


        private void OrbOnPositionClosed(PositionClosedEventArgs args)
        {
            var p = args.Position;
            if (p == null || !IsOwnOrbPosition(p))
                return;
            double risk = _orbPlannedRiskToday > 0 ? _orbPlannedRiskToday : 0.0;
            if (risk <= 0 && p.StopLoss.HasValue)
                risk = Math.Abs(p.EntryPrice - p.StopLoss.Value);
            if (risk <= 0) return;
            double perUnit = Symbol.TickValue / Symbol.TickSize;
            double riskMoney = p.VolumeInUnits * risk * perUnit;
            if (riskMoney <= 0) return;
            double r = p.NetProfit / riskMoney;

            // Guard: a resting entry can fill OUTSIDE python's walk window when
            // the feed goes silent across session end. Measured 2020-03-12 on
            // the verify build: a 13:00-13:25 UTC tick hole let the morning
            // SellStop fill at the first post-hole tick, broker 16:25, net -1.16
            // booked as R -0.015. Python fills only inside [window end, session
            // end) broker, so for python that day is flat (0.0R) and its breaker
            // does not advance. The fill's P&L is the platform's and stays; the
            // breaker ledger must stay python-equal, so out-of-window fills book 0R.
            var entryBroker = p.EntryTime + _orbBrokerOffset;
            int entryM = entryBroker.Hour * 60 + entryBroker.Minute;
            int armM = OrbSessionStartHour * 60 + OrbSessionStartMinute + OrbRangeMinutes;
            int endMv = OrbSessionEndHour * 60 + OrbSessionEndMinute;
            if (!(entryM >= armM && entryM < endMv))
            {
                Print("ORB OUT-OF-SESSION FILL | {0} | entry {1:yyyy-MM-dd HH:mm} broker-min {2} outside [{3},{4}) | booking 0.000R (python's walk never fills there)",
                      p.Label, entryBroker, entryM, armM, endMv);
                r = 0.0;
            }

            // Attribute R to the ENTRY's local day, like python: its day_pnl sums
            // each day's trades keyed by the day the trade opened. With complete
            // data every position closes the day it opened; the two diverge only
            // when a position survives into the next local day through a feed gap
            // (measured 2024-12-18 in the verify campaign). Booking into
            // _orbDayR[_orbDayR.Count-1] - the just-completed entry day's slot -
            // keeps the breaker state equal to python's through such a gap.
            var entryLocal = (p.EntryTime + _orbBrokerOffset).Date;
            var nowLocal = (Server.TimeInUtc + _orbBrokerOffset).Date;
            if (entryLocal != nowLocal && _orbDayR.Count > 0)
            {
                _orbDayR[_orbDayR.Count - 1] += r;
                Print("ORB CLOSED {0} {1:yyyy-MM-dd HH:mm} | net {2:F2} | riskMoney {3:F2} | R {4:+0.000;-0.000} | dayR {5:+0.000;-0.000} | reason {6} | booked to entry day {7:yyyy-MM-dd}",
                      p.Label, p.EntryTime, p.NetProfit, riskMoney, r,
                      _orbDayR[_orbDayR.Count - 1], args.Reason, entryLocal);
            }
            else
            {
                _orbTodayR += r;
                Print("ORB CLOSED {0} {1:yyyy-MM-dd HH:mm} | net {2:F2} | riskMoney {3:F2} | R {4:+0.000;-0.000} | dayR {5:+0.000;-0.000} | reason {6}",
                      p.Label, p.EntryTime, p.NetProfit, riskMoney, r, _orbTodayR, args.Reason);
            }
        }


        private void OrbResetRange()
        {
            _orbHi = 0; _orbLo = 0; _orbRangeTicks = 0; _orbArmed = false; _orbFirstWindowMinute = -1;
        }


        private void OrbFlatten()
        {
            foreach (var p in OwnOrbPositions())
                ClosePosition(p);
            OrbCancelPending();
        }


        private void OrbPlaceSide(bool isLong, DateTime local, double rangeHigh, double rangeLow)
        {
            // Python: buffer_pips * SYMBOL["point"]; TickSize is that point
            // (0.001 GBPJPY, 0.1 NAS100). NOT PipSize: 0.01 on GBPJPY is 10x.
            double buffer = OrbBufferPips * Symbol.TickSize;
            double entry = isLong ? rangeHigh + buffer : rangeLow - buffer;
            double sl = isLong ? rangeLow : rangeHigh;
            double risk = Math.Abs(entry - sl);
            if (risk <= 0) return;
            _orbPlannedRiskToday = risk;
            double units = OrbRiskUnits(risk);
            if (units <= 0) return;
            double tp = OrbRrTarget > 0 ? (isLong ? entry + risk * OrbRrTarget
                                                  : entry - risk * OrbRrTarget) : 0.0;

            // Entry orders die at session end (server time), mirroring python's
            // fill window [window end, session end). Without this, a tick hole
            // across session end leaves the order live: measured 2020-03-12,
            // the 13:00-13:25 UTC hole filled the morning SellStop twenty-five
            // minutes after session end, a trade python's walk never takes.
            var expiryServer = new DateTime(local.Year, local.Month, local.Day,
                                            OrbSessionEndHour, OrbSessionEndMinute, 0)
                               - _orbBrokerOffset;

            string orbLabel = OrbLabelPrefixValue() + (isLong ? "Long" : "Short");
            string orbWhere;
            if (EntryAlreadyHandled(orbLabel, SymbolName, isLong ? TradeType.Buy : TradeType.Sell,
                                    Server.TimeInUtc - local.TimeOfDay, out orbWhere))
            {
                if (isLong) { _orbLongSl = sl; _orbLongTp = tp > 0 ? tp : 0.0; }
                else { _orbShortSl = sl; _orbShortTp = tp > 0 ? tp : 0.0; }
                Print("ORB DUPLICATE GUARD | {0} | day {1:yyyy-MM-dd} | a {2} already exists for this side - NOT placed again",
                      isLong ? "LONG " : "SHORT", local, orbWhere);
                return;
            }

            PlaceStopOrder(isLong ? TradeType.Buy : TradeType.Sell,
                           SymbolName, units, entry,
                           OrbLabelPrefixValue() + (isLong ? "Long" : "Short"),
                           sl, tp > 0 ? tp : (double?)null,
                           ProtectionType.Absolute,
                           expiryServer);
            if (isLong) { _orbLongSl = sl; _orbLongTp = tp > 0 ? tp : 0.0; }
            else { _orbShortSl = sl; _orbShortTp = tp > 0 ? tp : 0.0; }
            Print("ORB ARM {0} | day {1:yyyy-MM-dd} | entry {2:F3} sl {3:F3} tp {4} units {5} | ticks {6}",
                  isLong ? "LONG " : "SHORT", local, entry, sl,
                  tp > 0 ? tp.ToString("F3") : "-", units, _orbRangeTicks);
        }


        private int OrbCancelPending()
        {
            int n = 0;
            string prefix = OrbLabelPrefixValue();
            foreach (var o in PendingOrders)
                if (o.Label != null && o.Label.StartsWith(prefix, StringComparison.Ordinal))
                {
                    CancelPendingOrder(o);
                    n++;
                }
            return n;
        }


        // Units so an adverse move of priceRisk costs FixedRisk in account
        // currency. TickValue/TickSize already embeds the quote-to-account
        // conversion - do NOT divide by price for a JPY pair.
        private double OrbRiskUnits(double priceRisk)
        {
            if (priceRisk <= 0 || OrbFixedRisk <= 0) return 0;
            double tickValue = Symbol.TickValue;
            double tickSize = Symbol.TickSize;
            if (tickValue <= 0 || tickSize <= 0) return 0;
            double ticks = priceRisk / tickSize;
            if (ticks <= 0) return 0;
            double perUnit = tickValue * ticks;
            if (perUnit <= 0) return 0;
            double step = Symbol.VolumeInUnitsStep;
            double units = Math.Floor(OrbFixedRisk / perUnit / step) * step;
            // Cap and floor mirror python/orb_tick_bt.py calc_lots: floor to the
            // volume step, cap at min(symbol max volume, MaxLots) in LOTS, then
            // clamp UP to the minimum volume - Python takes the trade at minimum
            // size rather than refusing it, so the port does the same.
            double lotSize = Symbol.LotSize;
            double capLots = Math.Min(Symbol.VolumeInUnitsMax / lotSize, OrbMaxLots);
            double maxUnits = Math.Floor((capLots * lotSize) / step) * step;
            if (units > maxUnits) units = maxUnits;
            double minUnits = Symbol.VolumeInUnitsMin;
            if (units < minUnits) units = minUnits;
            return units;
        }


        // =====================================================================
        // BREAKOUT A - LOGIC
        // Long-only Asian range breakout: the range is built from ticks in the
        // session window, gated once on the EMA of the last CLOSED bar, then a
        // single stop-buy rests at the trimmed high with its stop at the
        // trimmed low. Everything dies at the exit hour.
        // =====================================================================
        private string BoaPrefix()
        {
            return string.IsNullOrEmpty(BreakoutALabelPrefix) ? "BOA_" : BreakoutALabelPrefix.Trim();
        }

        private bool IsOwnBreakoutAPosition(Position pos)
        {
            return pos != null
                && string.Equals(pos.SymbolName, BreakoutASymbol, StringComparison.OrdinalIgnoreCase)
                && pos.Label != null
                && pos.Label.StartsWith(BoaPrefix(), StringComparison.Ordinal);
        }

        private List<Position> OwnBreakoutAPositions()
        {
            var list = new List<Position>();
            foreach (var p in Positions)
                if (IsOwnBreakoutAPosition(p))
                    list.Add(p);
            return list;
        }


        private void BreakoutAStart()
        {
            if (!EnableBreakoutAStrategy)
            {
                Print("Breakout A disabled.");
                return;
            }

            if (string.IsNullOrEmpty(BreakoutASymbol)) BreakoutASymbol = "USDJPY";
            if (BreakoutARangeEndHour <= BreakoutARangeStartHour) BreakoutARangeEndHour = BreakoutARangeStartHour + 3;
            if (BreakoutAExitHour <= BreakoutARangeEndHour) BreakoutAExitHour = BreakoutARangeEndHour + 1;
            if (BreakoutAEmaPeriod <= 0) BreakoutAEmaPeriod = 75;
            if (BreakoutALots <= 0) BreakoutALots = 0.1;

            _boaSymbol = Symbols.GetSymbol(BreakoutASymbol);
            if (_boaSymbol == null)
            {
                Print("BOA | symbol '{0}' is not in the market watch - Breakout A will not trade.", BreakoutASymbol);
                return;
            }

            if (BreakoutAUseEma)
            {
                _boaBars = MarketData.GetBars(BreakoutAEmaTimeFrame, BreakoutASymbol);
                WarmUpBars(_boaBars, BreakoutAEmaPeriod * 5, "BOA EMA " + BreakoutASymbol + " " + BreakoutAEmaTimeFrame);
                _boaEma = Indicators.ExponentialMovingAverage(_boaBars.ClosePrices, BreakoutAEmaPeriod);
            }

            Print("BOA | {0} LONG ONLY | range {1:00}:00-{2:00}:00 exit {3:00}:00 | trim {4} pips | clock {5} | lots {6} | EMA gate {7} ({8}, {9})",
                BreakoutASymbol, BreakoutARangeStartHour, BreakoutARangeEndHour, BreakoutAExitHour,
                BreakoutARangeTrimPips, BreakoutASessionClock, BreakoutALots,
                BreakoutAUseEma, BreakoutAEmaPeriod, BreakoutAEmaTimeFrame);
        }


        private void BreakoutATick()
        {
            if (!EnableBreakoutAStrategy || _boaSymbol == null)
                return;

            DateTime wall = BoaWallClock(Server.TimeInUtc);

            if (wall.Date != _boaDay)
            {
                // A position carried past the exit hour can only happen when the
                // feed has no tick at the exit minute; the day roll closes it
                // rather than letting it ride into a new range.
                if (OwnBreakoutAPositions().Count > 0)
                    BreakoutAFlatten();
                else
                    BreakoutACancelPending();

                _boaDay = wall.Date;
                _boaHi = 0.0; _boaLo = 0.0; _boaTicks = 0; _boaFirstMinute = -1;
                _boaLocked = false; _boaPlaced = false; _boaFinished = false;
            }

            int m = wall.Hour * 60 + wall.Minute;
            int startM = BreakoutARangeStartHour * 60;
            int endM = BreakoutARangeEndHour * 60;
            int exitM = BreakoutAExitHour * 60;

            if (m >= exitM)
            {
                if (!_boaFinished)
                {
                    _boaFinished = true;
                    int closed = BreakoutAFlatten();
                    Print("BOA EXIT | {0:yyyy-MM-dd} {1:HH:mm} | flattened {2} position(s), cancelled resting orders",
                          wall, wall, closed);
                }
                return;
            }

            if (m >= startM && m < endM)
            {
                double bid = _boaSymbol.Bid;
                if (_boaTicks == 0)
                {
                    _boaHi = bid; _boaLo = bid; _boaFirstMinute = m;
                }
                else
                {
                    if (bid > _boaHi) _boaHi = bid;
                    if (bid < _boaLo) _boaLo = bid;
                }
                _boaTicks++;
                return;
            }

            // Lock and arm on the first tick at/after the window, not on one
            // exact minute: a feed gap in that minute must not cost the day.
            if (m >= endM && !_boaLocked)
            {
                _boaLocked = true;
                BreakoutAArm(wall);
            }
        }


        private void BreakoutAArm(DateTime wall)
        {
            if (_boaPlaced) return;

            if (_boaTicks <= 0)
            {
                Print("BOA SKIP | {0:yyyy-MM-dd} | no ticks inside the range window", wall);
                return;
            }

            double pip = _boaSymbol.PipSize;
            if (pip <= 0) return;

            double trim = BreakoutARangeTrimPips * pip;
            double level = _boaHi - trim;
            double slPips = (_boaHi - _boaLo) / pip - 2.0 * BreakoutARangeTrimPips;

            if (slPips <= 0)
            {
                Print("BOA SKIP | {0:yyyy-MM-dd} | range {1:F1} pips is inside the {2:F1}-pip trim",
                      wall, (_boaHi - _boaLo) / pip, BreakoutARangeTrimPips);
                return;
            }

            if (BreakoutAUseEma)
            {
                if (_boaEma == null || _boaEma.Result.Count < 2)
                {
                    Print("BOA SKIP | {0:yyyy-MM-dd} | EMA not ready", wall);
                    return;
                }

                double ema = _boaEma.Result.Last(1);
                if (double.IsNaN(ema))
                {
                    Print("BOA SKIP | {0:yyyy-MM-dd} | EMA is NaN", wall);
                    return;
                }

                if (_boaSymbol.Bid <= ema)
                {
                    Print("BOA GATE | {0:yyyy-MM-dd} | bid {1:F3} is not above EMA({2}, {3}) {4:F3} - stand aside",
                          wall, _boaSymbol.Bid, BreakoutAEmaPeriod, BreakoutAEmaTimeFrame, ema);
                    return;
                }
            }

            double units = _boaSymbol.QuantityToVolumeInUnits(BreakoutALots);
            units = _boaSymbol.NormalizeVolumeInUnits(units, RoundingMode.Down);
            if (units < _boaSymbol.VolumeInUnitsMin)
            {
                Print("BOA SKIP | {0} lots is below the symbol minimum", BreakoutALots);
                return;
            }

            _boaPlaced = true;
            string boaWhere;
            if (EntryAlreadyHandled(BoaPrefix() + "Long", BreakoutASymbol, TradeType.Buy,
                                    Server.TimeInUtc - wall.TimeOfDay, out boaWhere))
            {
                Print("BOA DUPLICATE GUARD | {0:yyyy-MM-dd} | a {1} already exists - NOT placed again", wall, boaWhere);
                return;
            }
#pragma warning disable CS0618
            PlaceStopOrder(TradeType.Buy, BreakoutASymbol, units, level,
                           BoaPrefix() + "Long", slPips, null);
#pragma warning restore CS0618

            Print("BOA ARM | {0:yyyy-MM-dd} {1:HH:mm} | range {2:F3}-{3:F3} ({4:F1} pips, {5} ticks) | entry {6:F3} | sl {7:F1} pips | units {8}",
                  wall, wall, _boaLo, _boaHi, (_boaHi - _boaLo) / pip, _boaTicks, level, slPips, units);
        }


        private int BreakoutAFlatten()
        {
            int n = 0;
            foreach (var p in OwnBreakoutAPositions())
            {
                ClosePosition(p);
                n++;
            }
            BreakoutACancelPending();
            return n;
        }


        private int BreakoutACancelPending()
        {
            int n = 0;
            string prefix = BoaPrefix();
            foreach (var o in PendingOrders)
                if (o.Label != null && o.Label.StartsWith(prefix, StringComparison.Ordinal))
                {
                    CancelPendingOrder(o);
                    n++;
                }
            return n;
        }


        // The wall clock the window hours are expressed in.
        //   0 = UTC
        //   1 = broker GMT+2/+3 (US DST)  - the Pepperstone clock the reference ran on
        //   2 = CET/CEST (EU DST)
        private DateTime BoaWallClock(DateTime utc)
        {
            switch (BreakoutASessionClock)
            {
                case 2:
                    {
                        bool eu = utc >= BoaEuDstStart(utc.Year) && utc < BoaEuDstEnd(utc.Year);
                        return utc.AddHours(eu ? 2.0 : 1.0);
                    }
                case 1:
                    {
                        bool us = utc >= BoaUsDstStart(utc.Year) && utc < BoaUsDstEnd(utc.Year);
                        return utc.AddHours(us ? 3.0 : 2.0);
                    }
                default:
                    return utc;
            }
        }

        private static DateTime BoaFirstSunday(int year, int month)
        {
            var first = new DateTime(year, month, 1);
            int offset = ((int)DayOfWeek.Sunday - (int)first.DayOfWeek + 7) % 7;
            return new DateTime(year, month, 1 + offset);
        }

        private static DateTime BoaSecondSunday(int year, int month) => BoaFirstSunday(year, month).AddDays(7);

        private static DateTime BoaLastSunday(int year, int month)
        {
            var last = new DateTime(year, month, DateTime.DaysInMonth(year, month));
            return last.AddDays(-(int)last.DayOfWeek);
        }

        private static DateTime BoaUsDstStart(int y) => BoaSecondSunday(y, 3).AddHours(7);   // 02:00 EST
        private static DateTime BoaUsDstEnd(int y) => BoaFirstSunday(y, 11).AddHours(6);     // 02:00 EDT
        private static DateTime BoaEuDstStart(int y) => BoaLastSunday(y, 3).AddHours(1);     // 01:00 UTC
        private static DateTime BoaEuDstEnd(int y) => BoaLastSunday(y, 10).AddHours(1);      // 01:00 UTC


        // =====================================================================
        // BREAKOUT B (GOLD) - LOGIC
        // ---------------------------------------------------------------------
        // The gold session-range breakout verified in MT5 (FINDINGS 44).
        //
        // The range is the bid high and low of the 03:00-08:00 UTC window,
        // the entry levels are the trimmed edges, the stop is 1.25% of the
        // entry price, and both sides rest as stop orders until one of them
        // fills - after which the other is taken away, because the strategy
        // is one entry per day. Everything is flat at 16:00 UTC.
        //
        // The relative-range filter drops days whose window range is narrow
        // against the mean of the last sessions, and the spread cap keeps
        // entries out of wide-spread moments.
        // =====================================================================
        private string BobPrefix()
        {
            return string.IsNullOrEmpty(BreakoutBLabelPrefix) ? "BOB_" : BreakoutBLabelPrefix.Trim();
        }

        private bool IsOwnBreakoutBPosition(Position pos)
        {
            return pos != null
                && string.Equals(pos.SymbolName, BreakoutBSymbol, StringComparison.OrdinalIgnoreCase)
                && pos.Label != null
                && pos.Label.StartsWith(BobPrefix(), StringComparison.Ordinal);
        }

        private List<Position> OwnBreakoutBPositions()
        {
            var list = new List<Position>();
            foreach (var p in Positions)
                if (IsOwnBreakoutBPosition(p))
                    list.Add(p);
            return list;
        }

        private double BobSpreadPct()
        {
            double ask = _bobSymbol.Ask;
            double bid = _bobSymbol.Bid;
            if (ask <= 0.0 || bid <= 0.0) return 0.0;
            double mid = (ask + bid) * 0.5;
            if (mid <= 0.0) return 0.0;
            return 100.0 * (ask - bid) / mid;
        }

        private bool BobSpreadOk()
        {
            if (BreakoutBMaxSpreadPct <= 0.0) return true;
            return BobSpreadPct() <= BreakoutBMaxSpreadPct;
        }

        // The broker clock is UTC+2 in winter and UTC+3 in summer (European
        // DST, the same rule the gold research was verified with). The base
        // offset is read off the live server clock and the summer hour is
        // added on the EU dates, so historical bars can be placed on the UTC
        // window the strategy trades.
        private bool BobIsEuDst(DateTime utc)
        {
            return utc >= BoaEuDstStart(utc.Year) && utc < BoaEuDstEnd(utc.Year);
        }

        private double BobBaseOffset()
        {
            bool euNow = BobIsEuDst(Server.TimeInUtc);
            return _bobBrokerOffset.TotalHours - (euNow ? 1.0 : 0.0);
        }

        private TimeSpan BobOffsetAt(DateTime utc)
        {
            return TimeSpan.FromHours(BobBaseOffset() + (BobIsEuDst(utc) ? 1.0 : 0.0));
        }

        private DateTime BobServerToUtc(DateTime server)
        {
            double baseOffset = BobBaseOffset();
            DateTime guess = server.AddHours(-baseOffset);
            double off = baseOffset + (BobIsEuDst(guess) ? 1.0 : 0.0);
            return server.AddHours(-off);
        }

        // The relative-range filter needs the previous sessions' window
        // ranges. Without them the first ten sessions of a fresh start would
        // be traded unfiltered, which is exactly the sample the filter
        // rejects. The platform's own minute series is therefore read for the
        // history - in a backtest it holds every minute from the start of the
        // run, so the filter is live from the tenth session; live, where only
        // the chart's own series is available, it warms up over ten sessions.
        // The per-session ranges are built from the minute bars, the same
        // construction the Python engine uses.
        private bool _bobHistoryLoadTried;

        private void BreakoutBSeedHistory()
        {
            if (BreakoutBRelRangeMin <= 0.0 || BreakoutBRelRangeLookback < 2)
                return;
            if (string.IsNullOrEmpty(BreakoutBSymbol))
                return;

            Bars bars;
            try
            {
                bars = MarketData.GetBars(TimeFrame.Minute, BreakoutBSymbol);
            }
            catch (Exception ex)
            {
                Print("BOB | minute series unavailable ({0}) - the relative-range filter uses the sessions this bot has seen", ex.Message);
                return;
            }
            if (bars == null || bars.Count == 0)
                return;

            // Optional: pull minute history back to the date the user chose, so
            // the relative-range filter is warm from the first session of the
            // run instead of only from the backtest start date.
            DateTime histStartUtc = DateTime.MinValue;
            bool haveHistStart = false;
            if (!string.IsNullOrWhiteSpace(BreakoutBHistoryStart))
            {
                haveHistStart = DateTime.TryParseExact(BreakoutBHistoryStart.Trim(), "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out histStartUtc);
                if (!haveHistStart && !_bobHistoryLoadTried)
                    Print("BOB | History Start Date '{0}' is not yyyy-MM-dd - ignored", BreakoutBHistoryStart);
            }
            if (BreakoutBRelRangeMin > 0)
            {
                // Automatic warm-up: enough calendar days for the lookback sessions plus
                // slack for weekends and holidays. A History Start Date that reaches
                // further back than this wins.
                DateTime autoStart = Server.TimeInUtc.Date.AddDays(-(int)Math.Ceiling(BreakoutBRelRangeLookback * 7.0 / 5.0 + 10.0));
                if (!haveHistStart || autoStart < histStartUtc)
                {
                    histStartUtc = autoStart;
                    haveHistStart = true;
                }
            }
            if (haveHistStart && !_bobHistoryLoadTried)
            {
                _bobHistoryLoadTried = true;
                DateTime wanted = histStartUtc.AddDays(-1);   // margin for the server/UTC offset
                int guard = 0;
                while (bars.Count > 0 && bars.OpenTimes[0] > wanted && guard < 500)
                {
                    int before = bars.Count;
                    try { bars.LoadMoreHistory(); }
                    catch (Exception ex) { Print("BOB | LoadMoreHistory failed: {0}", ex.Message); break; }
                    if (bars.Count <= before) break;          // no more data available
                    guard++;
                }
                Print("BOB | history load: oldest minute bar {0:yyyy-MM-dd HH:mm} (server time), requested from {1:yyyy-MM-dd}, {2} bars",
                      bars.OpenTimes[0], histStartUtc, bars.Count);
                if (bars.OpenTimes[0] > histStartUtc.AddDays(2))
                    Print("BOB | WARNING: the platform has no minute data back to {0:yyyy-MM-dd}; the filter will warm up from {1:yyyy-MM-dd}",
                          histStartUtc, bars.OpenTimes[0]);
            }

            // The broker clock has to line up with the live one, or the
            // history would be for the wrong window.
            DateTime check = BobServerToUtc(Server.Time);
            if (Math.Abs((check - Server.TimeInUtc).TotalMinutes) > 1.0)
                Print("BOB | WARNING: the broker clock is not on the European DST rule, the seeded history may be one hour out");

            var dayHigh = new Dictionary<DateTime, double>();
            var dayLow = new Dictionary<DateTime, double>();
            int startM = BreakoutBRangeStartHour * 60;
            int endM = BreakoutBRangeEndHour * 60;
            DateTime now = Server.TimeInUtc;
            DateTime today = now.Date;

            for (int i = 0; i < bars.Count; i++)
            {
                DateTime utc = BobServerToUtc(bars.OpenTimes[i]);
                // Only COMPLETED, PAST sessions may enter the history.
                // Today is excluded because the session being traded is not
                // part of the average it is compared against, and anything at
                // or after "now" is excluded so a series that reaches into
                // the future cannot leak into the filter. Both guards are
                // look-ahead protection, not tuning.
                if (utc.Date >= today || utc >= now)
                    continue;
                if (haveHistStart && utc.Date < histStartUtc.Date)
                    continue;
                int m = utc.Hour * 60 + utc.Minute;
                if (m < startM || m >= endM)
                    continue;
                double h = bars.HighPrices[i];
                double l = bars.LowPrices[i];
                if (!dayHigh.ContainsKey(utc.Date))
                {
                    dayHigh[utc.Date] = h;
                    dayLow[utc.Date] = l;
                    continue;
                }
                if (h > dayHigh[utc.Date]) dayHigh[utc.Date] = h;
                if (l < dayLow[utc.Date]) dayLow[utc.Date] = l;
            }

            if (dayHigh.Count <= _bobRangeHistory.Count)
                return;                       // our own sessions are further ahead

            // The history has to be in CHRONOLOGICAL order. Sorting the
            // percentages by value and keeping the last N would keep the N
            // LARGEST ranges instead of the N most recent ones, which lifts
            // the average and makes the filter reject most days.
            var history = new List<double>();
            var dates = new List<DateTime>(dayHigh.Keys);
            dates.Sort();
            foreach (var d in dates)
            {
                double mid = (dayHigh[d] + dayLow[d]) * 0.5;
                if (mid <= 0.0)
                    continue;
                double pct = 100.0 * (dayHigh[d] - dayLow[d]) / mid;
                if (pct > 0.0)
                    history.Add(pct);
            }
            while (history.Count > BreakoutBRelRangeLookback)
                history.RemoveAt(0);
            if (history.Count > 0)
            {
                _bobRangeHistory = history;
                // The span is logged so the audit is visible in the log: the
                // oldest and the newest session the average is built from,
                // and the newest must be before today.
                Print("BOB | relative-range history: {0} sessions, {1:yyyy-MM-dd} to {2:yyyy-MM-dd}, mean {3:F3}%",
                      _bobRangeHistory.Count, dates[0], dates[dates.Count - 1], BobHistoryMean());
            }
        }

        private double BobHistoryMean()
        {
            if (_bobRangeHistory.Count == 0)
                return 0.0;
            double sum = 0.0;
            foreach (var v in _bobRangeHistory) sum += v;
            return sum / _bobRangeHistory.Count;
        }

        // How many entries the day may take. One per day is the verified
        // rule; with the switch off the count comes from the input, and two is
        // the most the two resting orders can produce.
        private int BobMaxEntries()
        {
            if (BreakoutBOneEntryPerDay)
                return 1;
            int n = BreakoutBMaxEntriesPerDay;
            if (n < 1) n = 1;
            if (n > 2) n = 2;
            return n;
        }

        // The portfolio guard, with the position-count cap separable. The
        // daily-loss limit is always honoured; the position cap can be
        // ignored for this strategy, because with the other strategies
        // running it blocks most of its days and the trade count collapses.
        private bool BobPortfolioBlocked(out string reason)
        {
            reason = "";
            if (!EnablePortfolioGuard)
                return false;
            RefreshPortfolioDay();
            if (MaxPortfolioDailyLossUsd > 0 && _portfolioDailyRealized <= -Math.Abs(MaxPortfolioDailyLossUsd))
            {
                reason = "daily loss limit";
                return true;
            }
            if (!BreakoutBIgnorePositionCap && MaxCombinedPositions > 0 && CountPortfolioPositions() >= MaxCombinedPositions)
            {
                reason = string.Format("{0} portfolio positions, cap {1}", CountPortfolioPositions(), MaxCombinedPositions);
                return true;
            }
            return false;
        }

        private void BreakoutBStart()
        {
            if (!EnableBreakoutBStrategy)
            {
                Print("Breakout B (gold) disabled.");
                return;
            }

            if (string.IsNullOrEmpty(BreakoutBSymbol)) BreakoutBSymbol = "XAUUSD";
            if (BreakoutBRangeEndHour <= BreakoutBRangeStartHour) BreakoutBRangeEndHour = BreakoutBRangeStartHour + 5;
            if (BreakoutBExitHour <= BreakoutBRangeEndHour) BreakoutBExitHour = BreakoutBRangeEndHour + 1;
            if (BreakoutBLots <= 0) BreakoutBLots = 0.02;
            if (BreakoutBRelRangeLookback < 2) BreakoutBRelRangeLookback = 20;

            _bobSymbol = Symbols.GetSymbol(BreakoutBSymbol);
            if (_bobSymbol == null)
            {
                Print("BOB | symbol '{0}' is not in the market watch - Breakout B will not trade.", BreakoutBSymbol);
                return;
            }

            _bobBrokerOffset = Server.Time - Server.TimeInUtc;

            if (BreakoutBMaxEntriesPerDay > 2)
                Print("BOB | only two entries a day are possible (one per side), the {0} was capped", BreakoutBMaxEntriesPerDay);

            if (BreakoutBUseAtrTrail)
            {
                if (BreakoutBAtrPeriod < 2) BreakoutBAtrPeriod = 14;
                if (BreakoutBAtrMult <= 0) BreakoutBAtrMult = 3.0;
                _bobAtrBars = MarketData.GetBars(BreakoutBAtrTimeframe, BreakoutBSymbol);
                WarmUpBars(_bobAtrBars, BreakoutBAtrPeriod * 10, "BOB ATR " + BreakoutBSymbol + " " + BreakoutBAtrTimeframe);
                if (_bobAtrBars == null || _bobAtrBars.Count < BreakoutBAtrPeriod + 3)
                {
                    Print("BOB | ATR bars are not ready for {0} {1} - the ATR profit trail stays off",
                          BreakoutBAtrTimeframe, BreakoutBSymbol);
                    _bobAtrBars = null;
                }
            }

            Print("BOB | {0} BOTH SIDES | range {1:00}:00-{2:00}:00 UTC exit {3:00}:00 UTC | trim {4} | stop {5}% | lots {6} | rel >= {7} over {8} sessions | spread <= {9}% | max entries/day {10}",
                BreakoutBSymbol, BreakoutBRangeStartHour, BreakoutBRangeEndHour, BreakoutBExitHour,
                BreakoutBRangeTrim, BreakoutBStopPct, BreakoutBLots, BreakoutBRelRangeMin,
                BreakoutBRelRangeLookback, BreakoutBMaxSpreadPct, BobMaxEntries());
        }

        private void BreakoutBTick()
        {
            if (!EnableBreakoutBStrategy || _bobSymbol == null)
                return;

            // The window is a UTC window: the broker clock moves with DST, a
            // UTC one does not.
            DateTime wall = Server.TimeInUtc;

            if (wall.Date != _bobDay)
            {
                // A position carried past the exit hour can only happen when the
                // feed has no tick at the exit minute; the day roll closes it
                // rather than letting it ride into a new range.
                if (OwnBreakoutBPositions().Count > 0)
                    BreakoutBFlatten();
                else
                    BreakoutBCancelPending();

                // The finished session's range joins the history the
                // relative-range filter averages over.
                if (_bobDay != DateTime.MinValue && _bobRangePct > 0.0)
                {
                    _bobRangeHistory.Add(_bobRangePct);
                    while (_bobRangeHistory.Count > BreakoutBRelRangeLookback)
                        _bobRangeHistory.RemoveAt(0);
                    if (_bobRangeHistory.Count == 10)
                        Print("BOB | relative-range filter is live from here: {0} sessions of history, mean {1:F3}%",
                              _bobRangeHistory.Count, BobHistoryMean());
                }

                _bobDay = wall.Date;
                _bobHi = 0.0; _bobLo = 0.0; _bobTicks = 0; _bobRangePct = 0.0;
                _bobLocked = false; _bobPlaced = false; _bobEntries = 0;
                _bobSpreadBlocked = false; _bobFinished = false;
            }

            int m = wall.Hour * 60 + wall.Minute;
            int startM = BreakoutBRangeStartHour * 60;
            int endM = BreakoutBRangeEndHour * 60;
            int exitM = BreakoutBExitHour * 60 + BreakoutBExitMinute;

            if (m >= exitM)
            {
                if (!_bobFinished)
                {
                    _bobFinished = true;
                    int closed = BreakoutBFlatten();
                    Print("BOB EXIT | {0:yyyy-MM-dd} {1:HH:mm} | flattened {2} position(s), cancelled resting orders",
                          wall, wall, closed);
                }
                return;
            }

            if (m >= startM && m < endM)
            {
                double bid = _bobSymbol.Bid;
                if (_bobTicks == 0)
                {
                    _bobHi = bid; _bobLo = bid;
                }
                else
                {
                    if (bid > _bobHi) _bobHi = bid;
                    if (bid < _bobLo) _bobLo = bid;
                }
                _bobTicks++;
                return;
            }

            // Lock and arm on the first tick at/after the window, not on one
            // exact minute: a feed gap in that minute must not cost the day.
            if (m >= endM && !_bobLocked)
            {
                _bobLocked = true;
                BreakoutBArm(wall);
                return;
            }

            if (!_bobPlaced)
                return;

            // Max profit: close a position that has reached the target.
            // Guarded by > 0, so with the parameter off this block is a
            // single comparison and nothing else runs - the off path is
            // byte-for-byte the same behaviour as before the feature.
            if (BreakoutBMaxProfitPct > 0 && OwnBreakoutBPositions().Count > 0)
                BreakoutBMaxProfit(wall);

            // A new fill: count the open positions. The entry limit decides
            // whether the opposite side's resting order survives - one entry
            // per day takes it away, two entries per day leaves it so the
            // whipsaw side can still fill.
            int open = OwnBreakoutBPositions().Count;
            if (open > _bobEntries)
            {
                _bobEntries = open;
                int maxEntries = BobMaxEntries();
                if (_bobEntries >= maxEntries)
                {
                    BreakoutBCancelPending();
                    Print("BOB FILL | {0:yyyy-MM-dd} {1:HH:mm} | entry {2} of {3}, no more entries today",
                          wall, wall, _bobEntries, maxEntries);
                }
                else
                {
                    Print("BOB FILL | {0:yyyy-MM-dd} {1:HH:mm} | entry {2} of {3}, the opposite order stays",
                          wall, wall, _bobEntries, maxEntries);
                }
                return;
            }

            // The spread rail: while the spread is over the cap the resting
            // orders are withdrawn, and they go back when it normalises, so
            // one wide tick does not cost the day.
            if (BreakoutBMaxSpreadPct > 0 && !BobSpreadOk())
            {
                if (!_bobSpreadBlocked)
                {
                    BreakoutBCancelPending();
                    _bobSpreadBlocked = true;
                    Print("BOB SPREAD | {0:yyyy-MM-dd} {1:HH:mm} | spread {2:F4}% over the {3:F4}% cap, orders withdrawn",
                          wall, wall, BobSpreadPct(), BreakoutBMaxSpreadPct);
                }
                return;
            }
            if (_bobSpreadBlocked)
            {
                _bobSpreadBlocked = false;
                if (BobMaxEntries() > _bobEntries)
                {
                    BreakoutBPlaceOrders(wall);
                    Print("BOB SPREAD | {0:yyyy-MM-dd} {1:HH:mm} | spread back to {2:F4}%, orders re-armed",
                          wall, wall, BobSpreadPct());
                }
            }

            // The ATR profit trail, once the position is on.
            if (BreakoutBUseAtrTrail && _bobAtrBars != null)
                BreakoutBProtect();
        }

        //+------------------------------------------------------------------+
        //| Max profit - close the trade once the target is reached          |
        //+------------------------------------------------------------------+
        // Target is a percentage of the entry price, the same unit as the
        // stop. It is checked on every tick, so an intrabar spike is taken
        // at the market (and the fill is the bid/ask of that tick, not the
        // target price, so the backtest does not flatter the result).
        // Only called when BreakoutBMaxProfitPct > 0.
        private void BreakoutBMaxProfit(DateTime wall)
        {
            foreach (var p in OwnBreakoutBPositions())
            {
                double entry = p.EntryPrice;
                if (p.TradeType == TradeType.Buy)
                {
                    double target = entry * (1.0 + BreakoutBMaxProfitPct / 100.0);
                    if (_bobSymbol.Bid >= target)
                    {
                        Print("BOB PROFIT | {0:yyyy-MM-dd} {1:HH:mm} | long at max profit {2:F2}% ({3:F2} -> {4:F2})",
                              wall, wall, BreakoutBMaxProfitPct, entry, _bobSymbol.Bid);
                        ClosePosition(p);
                    }
                }
                else
                {
                    double target = entry * (1.0 - BreakoutBMaxProfitPct / 100.0);
                    if (_bobSymbol.Ask <= target)
                    {
                        Print("BOB PROFIT | {0:yyyy-MM-dd} {1:HH:mm} | short at max profit {2:F2}% ({3:F2} -> {4:F2})",
                              wall, wall, BreakoutBMaxProfitPct, entry, _bobSymbol.Ask);
                        ClosePosition(p);
                    }
                }
            }
        }

        //+------------------------------------------------------------------+
        //| ATR profit trail                                                |
        //+------------------------------------------------------------------+
        // Once a trade is up BreakoutBAtrStartPct, the stop follows the
        // best price since entry at ATR(M1..) x multiplier and is never
        // allowed below entry + BreakoutBLockPct. It is recomputed on each
        // new closed ATR bar and only ever tightens, so a trade that has
        // run can no longer turn into a loss, while the distance stays
        // volatility-scaled instead of a fixed bar count.
        private void BreakoutBProtect()
        {
            var bars = _bobAtrBars;
            int lastClosedIdx = bars.Count - 2;
            if (lastClosedIdx < BreakoutBAtrPeriod + 1)
                return;

            DateTime barTime = bars.OpenTimes[lastClosedIdx];
            if (barTime == _bobAtrBarTime)
                return;
            _bobAtrBarTime = barTime;

            // ATR of the last BreakoutBAtrPeriod closed bars.
            double sum = 0.0;
            for (int i = 0; i < BreakoutBAtrPeriod; i++)
            {
                int idx = lastClosedIdx - i;
                double prevClose = bars.ClosePrices[idx - 1];
                double tr = bars.HighPrices[idx] - bars.LowPrices[idx];
                tr = Math.Max(tr, Math.Abs(bars.HighPrices[idx] - prevClose));
                tr = Math.Max(tr, Math.Abs(bars.LowPrices[idx] - prevClose));
                sum += tr;
            }
            double atr = sum / BreakoutBAtrPeriod;
            if (atr <= 0.0)
                return;

            double tick = _bobSymbol.TickSize;
            foreach (var p in OwnBreakoutBPositions())
            {
                bool isLong = p.TradeType == TradeType.Buy;
                double entry = p.EntryPrice;
                double current = p.StopLoss ?? 0.0;

                // Best price since the entry, live price included.
                double best = isLong ? double.MinValue : double.MaxValue;
                for (int i = lastClosedIdx; i >= 0; i--)
                {
                    if (bars.OpenTimes[i] < p.EntryTime)
                        continue;
                    if (isLong) best = Math.Max(best, bars.HighPrices[i]);
                    else best = Math.Min(best, bars.LowPrices[i]);
                }
                if (isLong)
                {
                    if (best == double.MinValue) best = _bobSymbol.Bid;
                    else best = Math.Max(best, _bobSymbol.Bid);
                }
                else
                {
                    if (best == double.MaxValue) best = _bobSymbol.Ask;
                    else best = Math.Min(best, _bobSymbol.Ask);
                }

                double mfePct = isLong
                    ? (best - entry) / entry * 100.0
                    : (entry - best) / entry * 100.0;
                if (mfePct < BreakoutBAtrStartPct)
                    continue;

                double candidate = isLong
                    ? best - atr * BreakoutBAtrMult
                    : best + atr * BreakoutBAtrMult;
                double floor = isLong
                    ? entry * (1.0 + BreakoutBLockPct / 100.0)
                    : entry * (1.0 - BreakoutBLockPct / 100.0);
                candidate = isLong ? Math.Max(candidate, floor) : Math.Min(candidate, floor);

                try
                {
                    if (isLong)
                    {
                        if (candidate > current && candidate <= _bobSymbol.Bid - tick)
                            p.ModifyStopLossPrice(candidate);
                    }
                    else
                    {
                        if (candidate < current && candidate >= _bobSymbol.Ask + tick)
                            p.ModifyStopLossPrice(candidate);
                    }
                }
                catch (Exception ex)
                {
                    Print("BOB | protect SL update failed: {0}", ex.Message);
                }
            }
        }

        private void BreakoutBArm(DateTime wall)
        {
            if (_bobPlaced) return;

            if (_bobTicks <= 0)
            {
                Print("BOB SKIP | {0:yyyy-MM-dd} | no ticks inside the range window", wall);
                return;
            }

            double mid = (_bobHi + _bobLo) * 0.5;
            double rangePct = mid > 0.0 ? 100.0 * (_bobHi - _bobLo) / mid : 0.0;
            _bobRangePct = rangePct;

            // The platform's minute series carries the sessions this bot has
            // not seen itself, which is what keeps the filter in step with
            // the reference from the tenth session on.
            BreakoutBSeedHistory();

            // Relative-range gate: today's window range against the mean of
            // the last sessions. Ten observations is the minimum, exactly as
            // in the Python engine.
            if (BreakoutBRelRangeMin > 0 && _bobRangeHistory.Count >= 10)
            {
                double sum = 0.0;
                foreach (var v in _bobRangeHistory) sum += v;
                double avg = sum / _bobRangeHistory.Count;
                double ratio = avg > 0.0 ? rangePct / avg : 0.0;
                if (ratio < BreakoutBRelRangeMin)
                {
                    Print("BOB SKIP | {0:yyyy-MM-dd} | range {1:F3}% of price = {2:F3} x the {3}-session average {4:F3}% (min {5:F2})",
                          wall, rangePct, ratio, _bobRangeHistory.Count, avg, BreakoutBRelRangeMin);
                    return;
                }
            }

            if (!BobSpreadOk())
            {
                Print("BOB SKIP | {0:yyyy-MM-dd} | spread {1:F4}% over the {2:F4}% cap",
                      wall, BobSpreadPct(), BreakoutBMaxSpreadPct);
                return;
            }

            if (BobPortfolioBlocked(out string blockReason))
            {
                Print("BOB SKIP | {0:yyyy-MM-dd} | portfolio guard blocked new entries ({1})", wall, blockReason);
                return;
            }

            double trim = BreakoutBRangeTrim;
            double longLevel = _bobHi - trim;
            double shortLevel = _bobLo + trim;

            if (BreakoutBStopPct <= 0)
            {
                Print("BOB SKIP | {0:yyyy-MM-dd} | no stop distance set", wall);
                return;
            }

            double units = _bobSymbol.QuantityToVolumeInUnits(BreakoutBLots);
            units = _bobSymbol.NormalizeVolumeInUnits(units, RoundingMode.Down);
            if (units < _bobSymbol.VolumeInUnitsMin)
            {
                Print("BOB SKIP | {0} lots is below the symbol minimum", BreakoutBLots);
                return;
            }

            _bobPlaced = true;
            BreakoutBPlaceOrders(wall);

            Print("BOB ARM | {0:yyyy-MM-dd} {1:HH:mm} | range {2:F2}-{3:F2} ({4:F3}% of price, {5} ticks) | long {6:F2} sl {7:F2} | short {8:F2} sl {9:F2} | units {10}",
                  wall, wall, _bobLo, _bobHi, rangePct, _bobTicks,
                  longLevel, longLevel * (1.0 - BreakoutBStopPct / 100.0),
                  shortLevel, shortLevel * (1.0 + BreakoutBStopPct / 100.0), units);
        }

        // The two orders. Kept separate from the arm so the spread rail can
        // put them back when the spread normalises.
        //
        // A side whose level is already through the market at the window
        // close is taken AT THE MARKET, which is what the reference engine
        // does; it is not skipped. The stop is the same percentage of the
        // entry price, so a market entry carries the same 1.25% risk.
        private void BreakoutBPlaceOrders(DateTime wall)
        {
            double trim = BreakoutBRangeTrim;
            double longLevel = _bobHi - trim;
            double shortLevel = _bobLo + trim;

            double units = _bobSymbol.QuantityToVolumeInUnits(BreakoutBLots);
            units = _bobSymbol.NormalizeVolumeInUnits(units, RoundingMode.Down);
            if (units < _bobSymbol.VolumeInUnitsMin)
                return;

            // The orders die at the exit hour: a tick hole across the exit
            // minute must not leave a stop order live into the next session.
            DateTime exitUtc = new DateTime(wall.Year, wall.Month, wall.Day, BreakoutBExitHour, BreakoutBExitMinute, 0);
            var expiryServer = exitUtc + BobOffsetAt(exitUtc);

            double pip = _bobSymbol.PipSize;
            if (pip <= 0.0)
                return;

            DateTime bobSince = new DateTime(wall.Year, wall.Month, wall.Day);
            string bobLongWhere, bobShortWhere;
            bool longHandled = EntryAlreadyHandled(BobPrefix() + "Long", BreakoutBSymbol, TradeType.Buy, bobSince, out bobLongWhere);
            bool shortHandled = EntryAlreadyHandled(BobPrefix() + "Short", BreakoutBSymbol, TradeType.Sell, bobSince, out bobShortWhere);

            if (longHandled)
                Print("BOB DUPLICATE GUARD | {0:yyyy-MM-dd} | long: a {1} already exists - NOT placed again", wall, bobLongWhere);
            else if (longLevel > _bobSymbol.Ask)
            {
                double longStop = longLevel * (1.0 - BreakoutBStopPct / 100.0);
#pragma warning disable CS0618
                PlaceStopOrder(TradeType.Buy, BreakoutBSymbol, units, longLevel,
                               BobPrefix() + "Long", longStop, null,
                               ProtectionType.Absolute, expiryServer);
#pragma warning restore CS0618
            }
            else
            {
                double ask = _bobSymbol.Ask;
                double stopPips = ask * BreakoutBStopPct / 100.0 / pip;
                var r = ExecuteMarketOrder(TradeType.Buy, BreakoutBSymbol, units,
                                            BobPrefix() + "Long", stopPips, null);
                if (!r.IsSuccessful)
                    Print("BOB | market BUY rejected: {0}", r.Error);
                else
                    Print("BOB MARKET | {0:yyyy-MM-dd} {1:HH:mm} | long taken at the market, the range was already through",
                          wall, wall);
            }

            if (shortHandled)
                Print("BOB DUPLICATE GUARD | {0:yyyy-MM-dd} | short: a {1} already exists - NOT placed again", wall, bobShortWhere);
            else if (shortLevel < _bobSymbol.Bid)
            {
                double shortStop = shortLevel * (1.0 + BreakoutBStopPct / 100.0);
#pragma warning disable CS0618
                PlaceStopOrder(TradeType.Sell, BreakoutBSymbol, units, shortLevel,
                               BobPrefix() + "Short", shortStop, null,
                               ProtectionType.Absolute, expiryServer);
#pragma warning restore CS0618
            }
            else
            {
                double bid = _bobSymbol.Bid;
                double stopPips = bid * BreakoutBStopPct / 100.0 / pip;
                var r = ExecuteMarketOrder(TradeType.Sell, BreakoutBSymbol, units,
                                            BobPrefix() + "Short", stopPips, null);
                if (!r.IsSuccessful)
                    Print("BOB | market SELL rejected: {0}", r.Error);
                else
                    Print("BOB MARKET | {0:yyyy-MM-dd} {1:HH:mm} | short taken at the market, the range was already through",
                          wall, wall);
            }
        }

        private int BreakoutBFlatten()
        {
            int n = 0;
            foreach (var p in OwnBreakoutBPositions())
            {
                ClosePosition(p);
                n++;
            }
            BreakoutBCancelPending();
            return n;
        }

        private int BreakoutBCancelPending()
        {
            int n = 0;
            string prefix = BobPrefix();
            foreach (var o in PendingOrders)
                if (o.Label != null && o.Label.StartsWith(prefix, StringComparison.Ordinal))
                {
                    CancelPendingOrder(o);
                    n++;
                }
            return n;
        }

        // =====================================================================
        // TREND PULLBACK STRATEGY - LOGIC
        // =====================================================================
        // Port of MultiSymbolTrendPullback.mq5 (long only). The MQL5 original
        // used one 1-second OnTimer loop for both jobs - trail stops
        // continuously, and poll IsNewBar for entries once the Entry-TF bar
        // rolled. This port uses the platform's own events instead: each
        // symbol's Tick event drives the trail on every tick of that symbol,
        // and the Entry-TF Bars.BarOpened drives the entry check exactly once
        // per bar. Same rules and inputs.
        //
        // MQL5 shift -> cAlgo index mapping:
        //   Entry-TF shift 1 (last closed bar) = bars.Count - 2
        //   Entry-TF shift 2 (bar before it)   = lastClosedIdx - 1
        //   D1 shift 1 (yesterday)             = DailyBars.Count - 2
        //
        // Lot sizing: MQL5 floors in lots and clamps to [minLot, maxLot]; this
        // port floors in units and clamps to [minUnits, maxUnits] - the same
        // rule once converted through LotSize, like the other ports here.
        // =====================================================================
        private static string PullbackPrefix(PullbackEngine engine)
        {
            return string.IsNullOrEmpty(engine.LabelPrefix) ? "TPB_" : engine.LabelPrefix.Trim();
        }


        private bool IsOwnPullbackPosition(Position pos, PullbackEngine engine)
        {
            return pos.Label != null &&
                   pos.Label.StartsWith(PullbackPrefix(engine), StringComparison.Ordinal);
        }


        private double PullbackNormalizePrice(Symbol symbol, double price)
        {
            // MQL5 NormalizeDouble(price, digits), rounding half away from zero.
            return Math.Round(price, symbol.Digits, MidpointRounding.AwayFromZero);
        }


        private void PullbackStart()
        {
            _pullbackEngines.Clear();

            var a = new PullbackEngine
            {
                DisplayName = "Trend Pullback A",
                LabelPrefix = PullbackLabelPrefix,
                Enabled = EnablePullbackStrategy,
                SymbolsCsv = PullbackSymbols,
                EntryTimeframe = PullbackEntryTimeframe,
                EntryEmaPeriod = PullbackEntryEmaPeriod,
                DailyFastEma = PullbackDailyFastEma,
                DailySlowEma = PullbackDailySlowEma,
                AtrPeriod = PullbackAtrPeriod,
                SlAtrMultiplier = PullbackSlAtrMultiplier,
                TrailAtrMultiplier = PullbackTrailAtrMultiplier,
                RiskPercent = PullbackRiskPercent,
            };

            var b = new PullbackEngine
            {
                DisplayName = "Trend Pullback B",
                LabelPrefix = PullbackBLabelPrefix,
                Enabled = EnablePullbackBStrategy,
                SymbolsCsv = PullbackBSymbols,
                EntryTimeframe = PullbackBEntryTimeframe,
                EntryEmaPeriod = PullbackBEntryEmaPeriod,
                DailyFastEma = PullbackBDailyFastEma,
                DailySlowEma = PullbackBDailySlowEma,
                AtrPeriod = PullbackBAtrPeriod,
                SlAtrMultiplier = PullbackBSlAtrMultiplier,
                TrailAtrMultiplier = PullbackBTrailAtrMultiplier,
                RiskPercent = PullbackBRiskPercent,
            };

            PullbackEngineStart(a);
            PullbackEngineStart(b);
        }


        private void PullbackEngineStart(PullbackEngine e)
        {
            if (string.IsNullOrEmpty(e.LabelPrefix))
                e.LabelPrefix = e.DisplayName.EndsWith("B") ? "TPB_" : "TPA_";

            // Two engines sharing a prefix would each adopt the other's
            // positions - the label is the only ownership marker there is.
            foreach (var other in _pullbackEngines)
                if (string.Equals(PullbackPrefix(other), PullbackPrefix(e), StringComparison.Ordinal))
                {
                    Print("{0}: label prefix '{1}' is already in use by {2} - engine idle",
                          e.DisplayName, e.LabelPrefix, other.DisplayName);
                    return;
                }

            var names = (e.SymbolsCsv ?? string.Empty)
                .Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();

            if (names.Count == 0)
            {
                Print("{0}: no symbols configured - strategy idle", e.DisplayName);
                return;
            }

            if (e.EntryEmaPeriod < 1 || e.DailyFastEma < 1 ||
                e.DailySlowEma < 1 || e.AtrPeriod < 1)
            {
                Print("{0}: indicator periods must be >= 1 - strategy idle", e.DisplayName);
                return;
            }

            foreach (var name in names)
            {
                var symbol = Symbols.GetSymbol(name);
                if (symbol == null)
                {
                    Print("{0}: symbol not found: {1}", e.DisplayName, name);
                    continue;
                }

                Bars entryBars = MarketData.GetBars(e.EntryTimeframe, name);
                Bars dailyBars = MarketData.GetBars(TimeFrame.Daily, name);
                WarmUpBars(entryBars, Math.Max(e.EntryEmaPeriod, e.AtrPeriod) * 5, e.DisplayName + " " + name + " entry bars");
                WarmUpBars(dailyBars, Math.Max(e.DailySlowEma, e.DailyFastEma) * 5, e.DisplayName + " " + name + " daily bars");
                if (entryBars == null || dailyBars == null)
                {
                    Print("{0}: could not load bars for: {1}", e.DisplayName, name);
                    continue;
                }

                if (symbol.VolumeInUnitsMin <= 0 || symbol.VolumeInUnitsMax <= 0 ||
                    symbol.VolumeInUnitsMax < symbol.VolumeInUnitsMin || symbol.VolumeInUnitsStep <= 0 ||
                    symbol.TickValue <= 0 || symbol.TickSize <= 0)
                {
                    Print("{0}: skipping {1} - unusable volume/tick spec (Min={2}, Max={3}, Step={4}, TickValue={5}, TickSize={6})",
                          e.DisplayName, name, symbol.VolumeInUnitsMin, symbol.VolumeInUnitsMax, symbol.VolumeInUnitsStep,
                          symbol.TickValue, symbol.TickSize);
                    continue;
                }

                var ps = new PullbackSymbolData
                {
                    Engine = e,
                    Name = name,
                    Symbol = symbol,
                    EntryBars = entryBars,
                    DailyBars = dailyBars,
                    EntryEma = Indicators.ExponentialMovingAverage(entryBars.ClosePrices, e.EntryEmaPeriod),
                    DailyFast = Indicators.ExponentialMovingAverage(dailyBars.ClosePrices, e.DailyFastEma),
                    DailySlow = Indicators.ExponentialMovingAverage(dailyBars.ClosePrices, e.DailySlowEma),
                    // The MT5 platform ATR (what the EA's iATR returns) is the
                    // average of the last Period true ranges - the indicator's
                    // cumulative-sum recursion ATR[i]=ATR[i-1]+(TR[i]-TR[i-P])/P
                    // equals an SMA of TR, NOT the Wilder smoothing MT4 used.
                    // Verified against the tester log: initial SL (x2.0) and
                    // 6207/6207 trailing updates (x2.5) fit SMA(TR,14) exactly.
                    Atr = Indicators.AverageTrueRange(entryBars, e.AtrPeriod, MovingAverageType.Simple)
                };

                entryBars.BarOpened += _ => PullbackOnBarOpened(ps);
                symbol.Tick += _ => PullbackOnSymbolTick(ps);

                e.Symbols.Add(ps);
                Print("{0}: subscribed {1} @ {2}", e.DisplayName, name, e.EntryTimeframe);
            }

            _pullbackEngines.Add(e);
            Print("{0} started ({1} symbols, prefix {2})", e.DisplayName, e.Symbols.Count, e.LabelPrefix);
        }


        private bool PullbackHasOpenPosition(PullbackEngine engine, string symbolName)
        {
            foreach (var pos in Positions)
                if (pos.SymbolName == symbolName && IsOwnPullbackPosition(pos, engine))
                    return true;
            return false;
        }


        private bool PullbackDailyBullishRegime(PullbackSymbolData ps)
        {
            // MQL5 shift 1 on D1 = the last completed daily bar.
            int d = ps.DailyBars.Count - 2;
            if (d < 1)
                return false;

            double dailyClose = ps.DailyBars.ClosePrices[d];
            double previousClose = ps.DailyBars.ClosePrices[d - 1];
            double fastEma = ps.DailyFast.Result[d];
            double slowEma = ps.DailySlow.Result[d];

            if (double.IsNaN(fastEma) || double.IsNaN(slowEma) || fastEma <= 0 || slowEma <= 0)
                return false;

            bool trendUp = fastEma > slowEma;
            bool priceAboveFast = dailyClose > fastEma;
            bool bullishDailyMomentum = dailyClose > previousClose;

            return trendUp && priceAboveFast && bullishDailyMomentum;
        }


        private bool PullbackLongSignal(PullbackSymbolData ps, int lastClosedIdx)
        {
            double ema1 = ps.EntryEma.Result[lastClosedIdx];
            double ema2 = ps.EntryEma.Result[lastClosedIdx - 1];
            if (double.IsNaN(ema1) || double.IsNaN(ema2) || ema1 <= 0 || ema2 <= 0)
                return false;

            double open1 = ps.EntryBars.OpenPrices[lastClosedIdx];
            double close1 = ps.EntryBars.ClosePrices[lastClosedIdx];
            double low1 = ps.EntryBars.LowPrices[lastClosedIdx];
            double high2 = ps.EntryBars.HighPrices[lastClosedIdx - 1];
            double close2 = ps.EntryBars.ClosePrices[lastClosedIdx - 1];

            bool pulledBackIntoEMA = low1 <= ema1 || close2 < ema2;
            bool bullishClose = close1 > open1;
            bool closeAboveEMA = close1 > ema1;
            bool momentumBreak = close1 > high2;

            return pulledBackIntoEMA && bullishClose && closeAboveEMA && momentumBreak;
        }


        private double PullbackPositionSize(PullbackSymbolData ps, double stopDistance)
        {
            double riskMoney = Account.Balance * (ps.Engine.RiskPercent / 100.0);
            double tickValue = ps.Symbol.TickValue;
            double tickSize = ps.Symbol.TickSize;
            if (riskMoney <= 0 || stopDistance <= 0 || tickValue <= 0 || tickSize <= 0)
                return 0;

            double lossPerUnit = stopDistance / tickSize * tickValue;
            if (lossPerUnit <= 0)
                return 0;

            double step = ps.Symbol.VolumeInUnitsStep;
            if (step <= 0)
                return 0;

            double units = Math.Floor(riskMoney / lossPerUnit / step) * step;
            units = Math.Max(ps.Symbol.VolumeInUnitsMin, Math.Min(ps.Symbol.VolumeInUnitsMax, units));
            return units;
        }


        private void PullbackOnBarOpened(PullbackSymbolData ps)
        {
            if (!ps.Engine.Enabled || IsPortfolioBlocked())
                return;

            // One trade at a time per symbol (the MQL5 HasOpenPosition gate).
            if (PullbackHasOpenPosition(ps.Engine, ps.Name))
                return;

            // Signal bars: shift 1 = last closed bar, shift 2 = the one before.
            int lastClosedIdx = ps.EntryBars.Count - 2;
            if (lastClosedIdx < 1)
                return;

            if (!PullbackDailyBullishRegime(ps))
                return;

            if (!PullbackLongSignal(ps, lastClosedIdx))
                return;

            double atr = ps.Atr.Result[lastClosedIdx];
            if (double.IsNaN(atr) || atr <= 0)
                return;

            double ask = ps.Symbol.Ask;
            if (ask <= 0)
                return;

            double slDistance = atr * ps.Engine.SlAtrMultiplier;
            double stopLoss = PullbackNormalizePrice(ps.Symbol, ask - slDistance);

            double units = PullbackPositionSize(ps, slDistance);
            if (units <= 0)
            {
                Print("{0}: {1} position size rounded to 0 - skipped", ps.Engine.DisplayName, ps.Name);
                return;
            }

            // Market orders take the stop loss in pips on this platform.
            double stopLossPips = (ask - stopLoss) / ps.Symbol.PipSize;

            var result = ExecuteMarketOrder(
                TradeType.Buy,
                ps.Name,
                units,
                PullbackPrefix(ps.Engine) + "Long",
                stopLossPips,
                null);

            if (!result.IsSuccessful)
                Print("{0}: {1} entry failed: {2}", ps.Engine.DisplayName, ps.Name, result.Error);
            else
                Print("{0}: {1} long opened | units {2} | SL {3} | {4:F1} pips",
                      ps.Engine.DisplayName, ps.Name, units, stopLoss, stopLossPips);
        }


        private void PullbackOnSymbolTick(PullbackSymbolData ps)
        {
            // MQL5 trailed on a 1-second timer; here every tick of the symbol
            // drives the same ATR trail. Management keeps running when the
            // strategy toggle is off (same convention as the CryptoEdge
            // engines), so open positions stay protected.
            int lastClosedIdx = ps.EntryBars.Count - 2;
            if (lastClosedIdx < 0)
                return;

            double atr = ps.Atr.Result[lastClosedIdx];
            if (double.IsNaN(atr) || atr <= 0)
                return;

            double bid = ps.Symbol.Bid;
            if (bid <= 0)
                return;

            double newStopLoss = PullbackNormalizePrice(ps.Symbol, bid - atr * ps.Engine.TrailAtrMultiplier);

            foreach (var pos in Positions)
            {
                if (pos.SymbolName != ps.Name) continue;
                if (pos.TradeType != TradeType.Buy) continue;
                if (!IsOwnPullbackPosition(pos, ps.Engine)) continue;

                // The stop can only move upward, like the MQL5 original.
                double currentSL = pos.StopLoss ?? 0.0;
                if (newStopLoss > currentSL)
                {
                    try
                    {
                        pos.ModifyStopLossPrice(newStopLoss);
                    }
                    catch (Exception ex)
                    {
                        Print("{0}: {1} trailing SL update failed: {2}", ps.Engine.DisplayName, ps.Name, ex.Message);
                    }
                }
            }
        }

        // =====================================================================
        // GOTOBI STRATEGY - PARAMETERS
        // ---------------------------------------------------------------------
        // Native port of FERG_GOTOBI_TOKYO_FIX_v1_02. Event dates rolled back to
        // previous JP business day, JST Mondays skipped. Long 03:00 JST exit
        // 09:55 JST; short entry 09:55 exit 10:20 JST. ATR H1(14)x2.5 stop,
        // fixed $100 risk. FX uses 3-pip spread cap; non-FX uses bps cap.
        // =====================================================================
        [Parameter("GOTOBI parameters below", Group = "======== GOTOBI DIVIDER ========", DefaultValue = "")]
        public string GotobiDivider { get; set; }

        [Parameter("Symbol (blank = chart)", Group = "Gotobi General", DefaultValue = "")]
        public string GotobiSymbol { get; set; }

        [Parameter("Legs", Group = "Gotobi General", DefaultValue = GotobiLegs.LongAndShort)]
        public GotobiLegs GotobiLegs { get; set; }

        [Parameter("Calendar", Group = "Gotobi General", DefaultValue = GotobiCalendar.FiveToTwentyFivePlusEom)]
        public GotobiCalendar GotobiCalendar { get; set; }

        [Parameter("Control", Group = "Gotobi General", DefaultValue = GotobiControl.EventDays)]
        public GotobiControl GotobiControl { get; set; }

        [Parameter("Skip JST Mondays", Group = "Gotobi General", DefaultValue = true)]
        public bool GotobiSkipJstMondays { get; set; }

        [Parameter("Require rise for short", Group = "Gotobi General", DefaultValue = false)]
        public bool GotobiRequireRiseForShort { get; set; }

        [Parameter("Require JPY symbol", Group = "Gotobi General", DefaultValue = true)]
        public bool GotobiRequireJpySymbol { get; set; }

        [Parameter("Label prefix [GTO]", Group = "Gotobi General", DefaultValue = "GTO_")]
        public string GotobiLabelPrefix { get; set; }

        [Parameter("Log events", Group = "Gotobi General", DefaultValue = true)]
        public bool GotobiLogEvents { get; set; }

        [Parameter("Long hour JST", Group = "Gotobi Times", DefaultValue = 3)]
        public int GotobiLongHourJst { get; set; }

        [Parameter("Long minute JST", Group = "Gotobi Times", DefaultValue = 0)]
        public int GotobiLongMinuteJst { get; set; }

        [Parameter("Fix hour JST", Group = "Gotobi Times", DefaultValue = 9)]
        public int GotobiFixHourJst { get; set; }

        [Parameter("Fix minute JST", Group = "Gotobi Times", DefaultValue = 55)]
        public int GotobiFixMinuteJst { get; set; }

        [Parameter("Short exit hour JST", Group = "Gotobi Times", DefaultValue = 10)]
        public int GotobiShortExitHourJst { get; set; }

        [Parameter("Short exit minute JST", Group = "Gotobi Times", DefaultValue = 20)]
        public int GotobiShortExitMinuteJst { get; set; }

        [Parameter("Entry grace minutes", Group = "Gotobi Times", DefaultValue = 2)]
        public int GotobiEntryGraceMinutes { get; set; }

        [Parameter("Risk mode", Group = "Gotobi Risk", DefaultValue = GotobiRiskMode.FixedUsdRisk)]
        public GotobiRiskMode GotobiRiskMode { get; set; }

        [Parameter("Lots (fixed-lots mode)", Group = "Gotobi Risk", DefaultValue = 0.01)]
        public double GotobiLots { get; set; }

        [Parameter("Risk percent", Group = "Gotobi Risk", DefaultValue = 0.5)]
        public double GotobiRiskPercent { get; set; }

        [Parameter("Fixed risk USD", Group = "Gotobi Risk", DefaultValue = 100.0)]
        public double GotobiFixedRiskUsd { get; set; }

        [Parameter("ATR period", Group = "Gotobi Risk", DefaultValue = 14)]
        public int GotobiAtrPeriod { get; set; }

        [Parameter("ATR multiplier", Group = "Gotobi Risk", DefaultValue = 2.5)]
        public double GotobiAtrMult { get; set; }

        [Parameter("Max spread pips (FX)", Group = "Gotobi Risk", DefaultValue = 3.0)]
        public double GotobiMaxSpreadPips { get; set; }

        [Parameter("Max spread bps (non-FX)", Group = "Gotobi Risk", DefaultValue = 3.0)]
        public double GotobiMaxSpreadBps { get; set; }

        // =====================================================================
    }
}


namespace cAlgo.Robots
{
    /// <summary>
    /// Japan Calendar - Generated from Gotobi_JapanCalendar.mqh (448 dates, 2000-01-01..2027-12-31).
    /// JPX non-session holiday proxy, not a verified bank-holiday feed.
    /// </summary>
    internal static class JapanCalendar
    {
        public const int StartYear = 2000;
        public const int EndYear = 2027;
        public static readonly int[] ClosedYmd =
        {
            20000103, 20000110, 20000211, 20000320, 20000503, 20000504, 20000505, 20000720, 20000915, 20001009,
            20001103, 20001123, 20010101, 20010102, 20010103, 20010108, 20010212, 20010320, 20010430, 20010503,
            20010504, 20010720, 20010924, 20011008, 20011123, 20011224, 20011231, 20020101, 20020102, 20020103,
            20020114, 20020211, 20020321, 20020429, 20020503, 20020506, 20020916, 20020923, 20021014, 20021104,
            20021223, 20021231, 20030101, 20030102, 20030103, 20030113, 20030211, 20030321, 20030429, 20030505,
            20030721, 20030915, 20030923, 20031013, 20031103, 20031124, 20031223, 20031231, 20040101, 20040102,
            20040112, 20040211, 20040429, 20040503, 20040504, 20040505, 20040719, 20040920, 20040923, 20041011,
            20041103, 20041123, 20041223, 20041231, 20050103, 20050110, 20050211, 20050321, 20050429, 20050503,
            20050504, 20050505, 20050718, 20050919, 20050923, 20051010, 20051103, 20051123, 20051223, 20051231, 20060102,
            20060103, 20060109, 20060321, 20060503, 20060504, 20060505, 20060717, 20060918, 20061009, 20061103,
            20061123, 20070101, 20070102, 20070103, 20070108, 20070212, 20070321, 20070430, 20070503, 20070504,
            20070716, 20070917, 20070924, 20071008, 20071123, 20071224, 20071231, 20080101, 20080102, 20080103,
            20080114, 20080211, 20080320, 20080429, 20080505, 20080506, 20080721, 20080915, 20080923, 20081013,
            20081103, 20081124, 20081223, 20081231, 20090101, 20090102, 20090112, 20090211, 20090320, 20090429,
            20090504, 20090505, 20090506, 20090720, 20090921, 20090922, 20090923, 20091012, 20091103, 20091123,
            20091223, 20091231, 20100101, 20100111, 20100211, 20100322, 20100429, 20100503, 20100504, 20100505,
            20100719, 20100920, 20100923, 20101011, 20101103, 20101123, 20101223, 20101231, 20110103, 20110110,
            20110211, 20110321, 20110429, 20110503, 20110504, 20110505, 20110718, 20110919, 20110923, 20111010,
            20111103, 20111123, 20111223, 20120102, 20120103, 20120109, 20120320, 20120430, 20120503, 20120504,
            20120716, 20120917, 20121008, 20121123, 20121224, 20121231, 20130101, 20130102, 20130103, 20130114,
            20130211, 20130320, 20130429, 20130503, 20130506, 20130715, 20130916, 20130923, 20131014, 20131104,
            20131223, 20131231, 20140101, 20140102, 20140103, 20140113, 20140211, 20140321, 20140429, 20140505,
            20140506, 20140721, 20140915, 20140923, 20141013, 20141103, 20141124, 20141223, 20141231, 20150101,
            20150102, 20150112, 20150211, 20150429, 20150504, 20150505, 20150506, 20150720, 20150921, 20150922,
            20150923, 20151012, 20151103, 20151123, 20151223, 20151231, 20160101, 20160111, 20160211, 20160321,
            20160429, 20160503, 20160504, 20160505, 20160718, 20160811, 20160919, 20160922, 20161010, 20161103,
            20161123, 20161223, 20170101, 20170102, 20170103, 20170109, 20170320, 20170503, 20170504, 20170505,
            20170717, 20170811, 20170918, 20171009, 20171103, 20171123, 20180101, 20180102, 20180103, 20180108,
            20180212, 20180321, 20180430, 20180503, 20180504, 20180716, 20180917, 20180924, 20181008, 20181123,
            20181224, 20181231, 20190101, 20190102, 20190103, 20190114, 20190211, 20190321, 20190429, 20190430,
            20190501, 20190502, 20190503, 20190506, 20190715, 20190812, 20190916, 20190923, 20191014, 20191022,
            20191104, 20191231, 20200101, 20200102, 20200103, 20200113, 20200211, 20200224, 20200320, 20200429,
            20200504, 20200505, 20200506, 20200723, 20200724, 20200810, 20200921, 20200922, 20201001, 20201103,
            20201123, 20201231, 20210101, 20210111, 20210211, 20210223, 20210429, 20210503, 20210504, 20210505,
            20210722, 20210723, 20210809, 20210920, 20210923, 20211103, 20211123, 20211231, 20220103, 20220110,
            20220211, 20220223, 20220321, 20220429, 20220503, 20220504, 20220505, 20220718, 20220811, 20220919,
            20220923, 20221010, 20221103, 20221123, 20221231, 20230102, 20230103, 20230109, 20230223, 20230321,
            20230429, 20230503, 20230504, 20230505, 20230717, 20230811, 20230918, 20231009, 20231103, 20231123,
            20240101, 20240102, 20240103, 20240108, 20240212, 20240223, 20240320, 20240429, 20240503, 20240506,
            20240715, 20240812, 20240916, 20240923, 20241014, 20241104, 20241231, 20250101, 20250102, 20250103,
            20250113, 20250211, 20250224, 20250320, 20250429, 20250505, 20250506, 20250721, 20250811, 20250915,
            20250923, 20251013, 20251103, 20251124, 20251231, 20260101, 20260102, 20260112, 20260211, 20260223,
            20260320, 20260429, 20260504, 20260505, 20260506, 20260720, 20260811, 20260921, 20260923, 20261012,
            20261103, 20261123, 20261231, 20270101, 20270111, 20270211, 20270223, 20270322, 20270429, 20270503,
            20270504, 20270505, 20270719, 20270811, 20270920, 20270923, 20271011, 20271103, 20271123, 20271231
        };
    }

    public enum GotobiLegs
    {
        LongOnly = 0,
        ShortOnly = 1,
        LongAndShort = 2
    }

    public enum GotobiCalendar
    {
        FiveToThirty = 0,
        FiveToTwentyFivePlusEom = 1,
        ThirtyPlusEom = 2
    }

    public enum GotobiControl
    {
        EventDays = 0,
        NonEventDays = 1,
        AllBankDays = 2
    }

    public enum GotobiRiskMode
    {
        FixedLots = 0,
        PercentRisk = 1,
        FixedUsdRisk = 2
    }

    /// <summary>
    /// Native port of FERG_GOTOBI_TOKYO_FIX_v1_02, embedded in PortfolioBot
    /// as a single independent engine.
    ///
    /// cTrader runs in UTC, so JST is simply UTC+9. Event dates are 5/10/15/
    /// 20/25/EOM rolled back to the previous JP business day; JST Mondays are
    /// skipped. Long 03:00 -> 09:55 JST, short 09:55 -> 10:20 JST, ATR H1(14)
    /// x 2.5 stop, fixed $100 risk, 3-pip spread cap by default.
    /// </summary>
    internal sealed class GotobiStrategy
    {
        private sealed class Engine
        {
            public string DisplayName;
            public string LabelPrefix;
            public bool Enabled;

            public string TradeSymbol;
            public GotobiLegs Legs;
            public GotobiCalendar Calendar;
            public GotobiControl Control;
            public bool SkipJstMondays;
            public bool RequireRiseForShort;
            public bool RequireJpySymbol;

            public int LongHourJst;
            public int LongMinuteJst;
            public int FixHourJst;
            public int FixMinuteJst;
            public int ShortExitHourJst;
            public int ShortExitMinuteJst;
            public int EntryGraceMinutes;

            public GotobiRiskMode RiskMode;
            public double Lots;
            public double RiskPercent;
            public double FixedRiskUsd;
            public int AtrPeriod;
            public double AtrMult;
            public double MaxSpreadPips;
            public double MaxSpreadBps;
            public bool LogEvents;

            public Symbol Symbol;
            public string SymbolName;
            public Bars H1Bars;
            public Bars M1Bars;
            public AverageTrueRange Atr;

            public Symbol QuoteToAccountSymbol;
            public bool QuoteToAccountInverse;
            public bool QuoteToAccountIdentity;
            public double FallbackQuoteToAccountRate;

            public DateTime LastStopGuardUtc = DateTime.MinValue;
            public DateTime LastLongAttemptUtc = DateTime.MinValue;
            public DateTime LastShortAttemptUtc = DateTime.MinValue;

            public int LastEventLogDay;
            public int LastLongSkipDay;
            public int LastShortSkipDay;
            public int LastLongMissedDay;
            public int LastShortMissedDay;
            public int LastObservedEventDay;
            public int LastLongEntryDay;
            public int LastShortEntryDay;

            public int EntryLongCount;
            public int EntryShortCount;
            public int SkipLongCount;
            public int SkipShortCount;
            public int EntryFailCount;
            public int ExitFailCount;
            public int RiskTrimmedPositions;
            public int RiskTrimTransactions;
            public int RiskEmergencyCloses;

            public bool ProcessingTick;
            public Action<SymbolTickEventArgs> TickHandler;
        }

        private readonly PortfolioBot _bot;
        private readonly Engine _engine;

        public GotobiStrategy(PortfolioBot bot)
        {
            _bot = bot;
            _engine = new Engine();
        }

        public void Start()
        {
            var e = _engine;
            e.DisplayName = "Gotobi Strategy";
            e.LabelPrefix = NormalizePrefix(_bot.GotobiLabelPrefix, "GTO_");
            e.Enabled = _bot.EnableGotobiStrategy;
            e.TradeSymbol = _bot.GotobiSymbol;
            e.Legs = _bot.GotobiLegs;
            e.Calendar = _bot.GotobiCalendar;
            e.Control = _bot.GotobiControl;
            e.SkipJstMondays = _bot.GotobiSkipJstMondays;
            e.RequireRiseForShort = _bot.GotobiRequireRiseForShort;
            e.RequireJpySymbol = _bot.GotobiRequireJpySymbol;
            e.LongHourJst = _bot.GotobiLongHourJst;
            e.LongMinuteJst = _bot.GotobiLongMinuteJst;
            e.FixHourJst = _bot.GotobiFixHourJst;
            e.FixMinuteJst = _bot.GotobiFixMinuteJst;
            e.ShortExitHourJst = _bot.GotobiShortExitHourJst;
            e.ShortExitMinuteJst = _bot.GotobiShortExitMinuteJst;
            e.EntryGraceMinutes = _bot.GotobiEntryGraceMinutes;
            e.RiskMode = _bot.GotobiRiskMode;
            e.Lots = _bot.GotobiLots;
            e.RiskPercent = _bot.GotobiRiskPercent;
            e.FixedRiskUsd = _bot.GotobiFixedRiskUsd;
            e.AtrPeriod = _bot.GotobiAtrPeriod;
            e.AtrMult = _bot.GotobiAtrMult;
            e.MaxSpreadPips = _bot.GotobiMaxSpreadPips;
            e.MaxSpreadBps = _bot.GotobiMaxSpreadBps;
            e.LogEvents = _bot.GotobiLogEvents;

            StartEngine(e);
        }

        public void Stop()
        {
            var e = _engine;
            if (e.TickHandler != null && e.Symbol != null)
            {
                try { e.Symbol.Tick -= e.TickHandler; }
                catch { }
                e.TickHandler = null;
            }

            if (e.Enabled)
            {
                _bot.Print($"GOTOBI SUMMARY {e.DisplayName} | symbol={e.SymbolName} | " +
                           $"entries_L={e.EntryLongCount} | entries_S={e.EntryShortCount} | " +
                           $"first_skips_L={e.SkipLongCount} | first_skips_S={e.SkipShortCount} | " +
                           $"entry_unconfirmed={e.EntryFailCount} | exit_unconfirmed={e.ExitFailCount} | " +
                           $"risk_trimmed_positions={e.RiskTrimmedPositions} | " +
                           $"risk_trim_transactions={e.RiskTrimTransactions} | " +
                           $"risk_emergency_closes={e.RiskEmergencyCloses}");
            }
        }

        public void TickAll()
        {
            Tick(_engine);
        }

        public bool IsOwnPosition(Position pos)
        {
            if (pos == null || pos.Label == null)
                return false;

            var e = _engine;
            if (pos.Label == LongLabel(e) || pos.Label == ShortLabel(e))
                return true;

            return false;
        }

        private static string NormalizePrefix(string prefix, string fallback)
        {
            return string.IsNullOrWhiteSpace(prefix) ? fallback : prefix.Trim();
        }

        private static string LongLabel(Engine e)
        {
            return e.LabelPrefix + "L";
        }

        private static string ShortLabel(Engine e)
        {
            return e.LabelPrefix + "S";
        }

        private void StartEngine(Engine e)
        {
            if (!e.Enabled)
            {
                _bot.Print($"{e.DisplayName} disabled.");
                return;
            }

            e.Symbol = ResolveSymbol(e.TradeSymbol);
            if (e.Symbol == null)
            {
                _bot.Print($"{e.DisplayName}: symbol '{(e.TradeSymbol ?? string.Empty).Trim()}' not found - engine idle");
                e.Enabled = false;
                return;
            }
            e.SymbolName = e.Symbol.Name;

            if (e.RequireJpySymbol && !IsJpyExposure(e))
            {
                _bot.Print($"{e.DisplayName}: JPY exposure required; resolved {e.SymbolName} - engine idle");
                e.Enabled = false;
                return;
            }

            if (e.RiskMode == GotobiRiskMode.FixedUsdRisk && _bot.Account.Asset.Name != "USD")
            {
                _bot.Print($"{e.DisplayName}: fixed USD risk requires a USD account, found {_bot.Account.Asset.Name} - engine idle");
                e.Enabled = false;
                return;
            }

            int entry = e.LongHourJst * 60 + e.LongMinuteJst;
            int fixing = e.FixHourJst * 60 + e.FixMinuteJst;
            int finish = e.ShortExitHourJst * 60 + e.ShortExitMinuteJst;

            if (e.AtrPeriod < 1 || e.AtrMult <= 0 || e.MaxSpreadPips < 0 || e.MaxSpreadBps < 0 ||
                e.EntryGraceMinutes < 0 || e.EntryGraceMinutes > 10 ||
                e.RiskPercent < 0 || e.Lots < 0 || e.FixedRiskUsd <= 0 ||
                e.LongHourJst < 0 || e.LongHourJst > 23 || e.FixHourJst < 0 || e.FixHourJst > 23 ||
                e.ShortExitHourJst < 0 || e.ShortExitHourJst > 23 ||
                e.LongMinuteJst < 0 || e.LongMinuteJst > 59 || e.FixMinuteJst < 0 || e.FixMinuteJst > 59 ||
                e.ShortExitMinuteJst < 0 || e.ShortExitMinuteJst > 59 ||
                entry + e.EntryGraceMinutes >= fixing ||
                fixing + e.EntryGraceMinutes >= finish ||
                e.Symbol.PipSize <= 0 || e.Symbol.Digits < 0 ||
                e.Symbol.VolumeInUnitsMin <= 0 ||
                e.Symbol.VolumeInUnitsMax < e.Symbol.VolumeInUnitsMin ||
                e.Symbol.VolumeInUnitsStep <= 0)
            {
                _bot.Print($"{e.DisplayName}: invalid parameters or unusable symbol spec - engine idle");
                e.Enabled = false;
                return;
            }

            ResolveQuoteConversion(e);
            EnsureData(e);

            // OnTick only fires for the chart symbol. When the trade symbol is
            // different, process that symbol's ticks too; the reentrancy guard
            // prevents the two paths from overlapping.
            if (!string.Equals(e.SymbolName, _bot.SymbolName, StringComparison.OrdinalIgnoreCase))
            {
                e.TickHandler = args => Tick(e);
                e.Symbol.Tick += e.TickHandler;
            }

            _bot.Print($"GOTOBI {e.DisplayName} | symbol={e.SymbolName} | legs={(int)e.Legs} | " +
                       $"calendar={(int)e.Calendar} | filter={(int)e.Control} | risk_mode={(int)e.RiskMode} | " +
                       $"fixed_USD={e.FixedRiskUsd:F2} | quote={QuoteAssetName(e)} | " +
                       $"conversion={QuoteToAccountDescription(e)} | spread_cap={SpreadCapDescription(e)} | " +
                       $"fx_pair={(IsFxPair(e) ? 1 : 0)} | prefix={e.LabelPrefix}");
        }

        private Symbol ResolveSymbol(string requested)
        {
            string name = (requested ?? string.Empty).Trim();
            if (name.Length == 0)
                return _bot.Symbol;

            Symbol resolved = TryGetSymbol(name);
            if (resolved == null)
                resolved = TryGetSymbol(name.ToUpperInvariant());
            return resolved;
        }

        private Symbol TryGetSymbol(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            try
            {
                return _bot.Symbols.GetSymbol(name);
            }
            catch
            {
                return null;
            }
        }

        private void Tick(Engine e)
        {
            if (!e.Enabled || e.Symbol == null || e.ProcessingTick)
                return;

            e.ProcessingTick = true;
            try
            {
                TickCore(e);
            }
            finally
            {
                e.ProcessingTick = false;
            }
        }

        private void TickCore(Engine e)
        {
            DateTime utc = _bot.Server.TimeInUtc;
            DateTime jst = utc.AddHours(9);

            // Always process exits before eligibility/holiday checks.
            CloseExpiredPositions(e, jst);
            GuardOwnStops(e, utc, false);

            if (jst.Year < JapanCalendar.StartYear || jst.Year > JapanCalendar.EndYear)
                return;

            AuditPriorEventOnDayChange(e, jst);
            if (!EventPassesFilter(e, jst))
                return;

            e.LastObservedEventDay = Ymd(jst);
            AuditMissedEntryWindows(e, jst);

            if (HasOwnPosition(e))
                return;

            int m = jst.Hour * 60 + jst.Minute;
            int longStart = e.LongHourJst * 60 + e.LongMinuteJst;
            int fixing = e.FixHourJst * 60 + e.FixMinuteJst;
            int today = Ymd(jst);

            if (e.LogEvents && e.LastEventLogDay != today &&
                ((m >= longStart && m <= longStart + e.EntryGraceMinutes) ||
                 (m >= fixing && m <= fixing + e.EntryGraceMinutes)))
            {
                _bot.Print($"GOTOBI {e.DisplayName} EVENT | jst={jst:yyyy.MM.dd HH:mm} | utc={utc:yyyy.MM.dd HH:mm} | " +
                           $"fix={e.FixHourJst:00}:{e.FixMinuteJst:00} | calendar={(int)e.Calendar}");
                e.LastEventLogDay = today;
            }

            if (e.Legs != GotobiLegs.ShortOnly && m >= longStart && m <= longStart + e.EntryGraceMinutes)
                TryOpenLeg(e, true, jst, utc);
            else if (e.Legs != GotobiLegs.LongOnly && m >= fixing && m <= fixing + e.EntryGraceMinutes)
                TryOpenLeg(e, false, jst, utc);
        }

        // ------------------------------------------------------------------
        // Data / indicators
        // ------------------------------------------------------------------

        private bool EnsureData(Engine e)
        {
            if (e.H1Bars == null)
            {
                e.H1Bars = _bot.MarketData.GetBars(TimeFrame.Hour, e.SymbolName);
                _bot.WarmUpBars(e.H1Bars, e.AtrPeriod * 10, "Gotobi H1 " + e.SymbolName);
            }
            if (e.H1Bars == null)
                return false;
            if (e.Atr == null)
                e.Atr = _bot.Indicators.AverageTrueRange(e.H1Bars, e.AtrPeriod, MovingAverageType.WilderSmoothing);
            return e.Atr != null;
        }

        private double StopDistance(Engine e)
        {
            if (!EnsureData(e) || e.H1Bars.Count < e.AtrPeriod + 2)
                return 0;

            // MT5 CopyBuffer(handle, 0, 1, 1): ATR of the last COMPLETED H1 bar.
            double atr = e.Atr.Result.Last(1);
            if (double.IsNaN(atr) || double.IsInfinity(atr) || atr <= 0)
                return 0;

            return Math.Max(atr * e.AtrMult, MinimumStopPrice(e, e.Symbol.Ask));
        }

        private double MinimumStopPrice(Engine e, double referencePrice)
        {
            double minStopPrice;
            if (e.Symbol.MinDistanceType == SymbolMinDistanceType.Pips)
                minStopPrice = e.Symbol.MinStopLossDistance * e.Symbol.PipSize;
            else
                minStopPrice = referencePrice * e.Symbol.MinStopLossDistance / 100.0;

            // Mirror MT5: (stops + 3) points.
            return minStopPrice + 3.0 * e.Symbol.TickSize;
        }

        // ------------------------------------------------------------------
        // Japan calendar / event filter
        // ------------------------------------------------------------------

        private static int Ymd(DateTime dt)
        {
            return dt.Year * 10000 + dt.Month * 100 + dt.Day;
        }

        private static bool IsJpClosedDate(int ymd)
        {
            int left = 0;
            int right = JapanCalendar.ClosedYmd.Length - 1;
            while (left <= right)
            {
                int mid = (left + right) / 2;
                if (JapanCalendar.ClosedYmd[mid] == ymd)
                    return true;
                if (JapanCalendar.ClosedYmd[mid] < ymd)
                    left = mid + 1;
                else
                    right = mid - 1;
            }
            return false;
        }

        private static bool IsJpBusinessDay(DateTime date)
        {
            if (date.Year < JapanCalendar.StartYear || date.Year > JapanCalendar.EndYear)
                return false; // Fail closed beyond embedded holiday coverage.
            if (date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday)
                return false;
            return !IsJpClosedDate(Ymd(date));
        }

        private static DateTime RollToPreviousJpBusinessDay(DateTime date)
        {
            for (int k = 0; k < 12; k++)
            {
                if (IsJpBusinessDay(date))
                    return date;
                date = date.AddDays(-1);
            }
            return DateTime.MinValue;
        }

        private bool IsGotobiEventDate(Engine e, DateTime jst)
        {
            int today = Ymd(jst);

            // Cover current event month AND the next month for early-month dates
            // rolled back across a month boundary due to Jan 1-3 bank closures.
            for (int forward = 0; forward <= 1; forward++)
            {
                int y = jst.Year;
                int m = jst.Month + forward;
                if (m > 12)
                {
                    m -= 12;
                    y++;
                }

                int dim = DateTime.DaysInMonth(y, m);
                var candidates = new List<int> { 5, 10, 15, 20, 25 };

                if (e.Calendar == GotobiCalendar.FiveToThirty || e.Calendar == GotobiCalendar.ThirtyPlusEom)
                    candidates.Add(30);
                if (e.Calendar == GotobiCalendar.FiveToTwentyFivePlusEom || e.Calendar == GotobiCalendar.ThirtyPlusEom)
                    candidates.Add(dim);

                foreach (int c in candidates)
                {
                    if (c > dim)
                        continue;
                    DateTime candidate = RollToPreviousJpBusinessDay(new DateTime(y, m, c));
                    if (candidate != DateTime.MinValue && Ymd(candidate) == today)
                        return true;
                }
            }
            return false;
        }

        private bool EventPassesFilter(Engine e, DateTime jst)
        {
            if (!IsJpBusinessDay(jst))
                return false;
            if (e.SkipJstMondays && jst.DayOfWeek == DayOfWeek.Monday)
                return false;

            bool gotobi = IsGotobiEventDate(e, jst);
            if (e.Control == GotobiControl.AllBankDays)
                return true;
            if (e.Control == GotobiControl.NonEventDays)
                return !gotobi;
            return gotobi;
        }

        // ------------------------------------------------------------------
        // Position helpers
        // ------------------------------------------------------------------

        private bool HasOwnPosition(Engine e)
        {
            return _bot.Positions.FindAll(LongLabel(e), e.SymbolName).Length > 0 ||
                   _bot.Positions.FindAll(ShortLabel(e), e.SymbolName).Length > 0;
        }

        private bool HasPriorEntry(Engine e, int jstDay, bool longLeg)
        {
            if (longLeg ? e.LastLongEntryDay == jstDay : e.LastShortEntryDay == jstDay)
                return true;

            HistoricalTrade[] trades = _bot.History.FindAll(
                longLeg ? LongLabel(e) : ShortLabel(e),
                e.SymbolName,
                longLeg ? TradeType.Buy : TradeType.Sell);

            if (trades == null)
                return false;

            foreach (HistoricalTrade trade in trades)
            {
                if (Ymd(trade.EntryTime.AddHours(9)) == jstDay)
                    return true;
            }
            return false;
        }

        private void CloseExpiredPositions(Engine e, DateTime jst)
        {
            int today = Ymd(jst);
            int nowMinutes = jst.Hour * 60 + jst.Minute;
            int longEnd = e.FixHourJst * 60 + e.FixMinuteJst;
            int shortEnd = e.ShortExitHourJst * 60 + e.ShortExitMinuteJst;

            foreach (Position pos in _bot.Positions.ToArray())
            {
                if (!string.Equals(pos.SymbolName, e.SymbolName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (pos.Label != LongLabel(e) && pos.Label != ShortLabel(e))
                    continue;

                int positionDay = Ymd(pos.EntryTime.AddHours(9));
                bool isLong = pos.TradeType == TradeType.Buy;
                int due = isLong ? longEnd : shortEnd;

                if (positionDay < today || (positionDay == today && nowMinutes >= due))
                {
                    TradeResult result = _bot.ClosePosition(pos);
                    if (result != null && result.IsSuccessful)
                    {
                        if (e.LogEvents)
                            _bot.Print($"GOTOBI {e.DisplayName} EXIT | id={pos.Id} | jst={jst:yyyy.MM.dd HH:mm} | " +
                                       $"long={(isLong ? 1 : 0)} | volume={pos.VolumeInUnits} | rc=OK");
                    }
                    else
                    {
                        e.ExitFailCount++;
                        _bot.Print($"GOTOBI {e.DisplayName} EXIT_UNCONFIRMED | id={pos.Id} | jst={jst:yyyy.MM.dd HH:mm} | " +
                                   $"volume={pos.VolumeInUnits} | error={result?.Error}");
                    }
                }
            }
        }

        // Confirm a protective SL remains server-side; never intentionally run naked.
        private void GuardOwnStops(Engine e, DateTime utc, bool force)
        {
            if (!force && e.LastStopGuardUtc != DateTime.MinValue &&
                (utc - e.LastStopGuardUtc).TotalSeconds < 30)
                return;
            e.LastStopGuardUtc = utc;

            foreach (Position pos in _bot.Positions.ToArray())
            {
                if (!string.Equals(pos.SymbolName, e.SymbolName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (pos.Label != LongLabel(e) && pos.Label != ShortLabel(e))
                    continue;

                bool isLong = pos.TradeType == TradeType.Buy;
                double? sl = pos.StopLoss;
                bool valid = sl.HasValue && sl.Value > 0 &&
                             (isLong ? sl.Value < pos.EntryPrice : sl.Value > pos.EntryPrice);
                if (valid)
                    continue;

                _bot.Print($"GOTOBI {e.DisplayName} UNPROTECTED | id={pos.Id} | sl={sl} | entry={pos.EntryPrice} | action=CLOSE");
                TradeResult result = _bot.ClosePosition(pos);
                if (result == null || !result.IsSuccessful)
                    _bot.Print($"GOTOBI {e.DisplayName} EMERGENCY_CLOSE_UNCONFIRMED | id={pos.Id} | error={result?.Error}");
            }
        }

        // ------------------------------------------------------------------
        // Entries
        // ------------------------------------------------------------------

        private void TryOpenLeg(Engine e, bool longLeg, DateTime jst, DateTime utc)
        {
            if (HasOwnPosition(e))
                return;

            int today = Ymd(jst);

            if (HasPriorEntry(e, today, longLeg))
                return;

            if (_bot.GotobiPortfolioBlocked())
            {
                LogLegSkip(e, longLeg, today, "PORTFOLIO_GUARD");
                return;
            }

            if (!longLeg && e.RequireRiseForShort && !HasPreFixRise(e, jst))
            {
                LogLegSkip(e, longLeg, today, "NO_PRE_FIX_RISE_OR_M1_MISSING");
                return;
            }

            if (!IsMarketOpen(e))
            {
                LogLegSkip(e, longLeg, today, "MARKET_CLOSED");
                return;
            }

            double ask = e.Symbol.Ask;
            double bid = e.Symbol.Bid;
            if (ask <= 0 || bid <= 0 || ask < bid)
            {
                LogLegSkip(e, longLeg, today, "BAD_QUOTE");
                return;
            }

            if (e.Symbol.PipSize <= 0)
            {
                LogLegSkip(e, longLeg, today, "INVALID_PIP_SIZE");
                return;
            }

            bool fxPair = IsFxPair(e);
            double spreadPrice = ask - bid;
            double spreadPips = spreadPrice / e.Symbol.PipSize;
            double mid = (ask + bid) / 2.0;
            double spreadBps = mid > 0 ? spreadPrice / mid * 10000.0 : double.MaxValue;
            double spreadValue = fxPair ? spreadPips : spreadBps;
            double spreadCap = fxPair ? e.MaxSpreadPips : e.MaxSpreadBps;

            if (spreadValue > spreadCap)
            {
                LogLegSkip(e, longLeg, today, fxPair
                    ? $"SPREAD_{spreadValue:F2}_ABOVE_{spreadCap:F2}"
                    : $"SPREAD_{spreadValue:F2}BPS_ABOVE_{spreadCap:F2}BPS");
                return;
            }

            double distance = StopDistance(e);
            if (distance <= 0)
            {
                LogLegSkip(e, longLeg, today, "ATR_NOT_READY");
                return;
            }

            // MT5: distance = max(ATR*mult, (stops+3)*point + spread).
            distance = Math.Max(distance, MinimumStopPrice(e, ask) + spreadPrice);

            TradeType type = longLeg ? TradeType.Buy : TradeType.Sell;
            double entry = longLeg ? ask : bid;
            double tickSize = e.Symbol.TickSize;
            if (tickSize <= 0)
                tickSize = Math.Pow(10, -e.Symbol.Digits);
            if (tickSize <= 0)
            {
                LogLegSkip(e, longLeg, today, "INVALID_TICK_SIZE");
                return;
            }

            // Tick-size alignment AWAY from entry; never accidentally tighten
            // the minimum stop.
            double rawStop = entry + (longLeg ? -distance : distance);
            double sl = longLeg
                ? Math.Floor(rawStop / tickSize + 1e-10) * tickSize
                : Math.Ceiling(rawStop / tickSize - 1e-10) * tickSize;
            sl = Math.Round(sl, e.Symbol.Digits);

            if (sl <= 0 || (longLeg && sl >= entry) || (!longLeg && sl <= entry))
            {
                LogLegSkip(e, longLeg, today, "INVALID_SL_SIDE");
                return;
            }

            double volume = RiskSizedVolume(e, type, entry, sl, distance);
            if (volume <= 0)
            {
                LogLegSkip(e, longLeg, today, "RISK_SIZE_BELOW_MIN_OR_MARGIN_CALC");
                return;
            }

            // Retry definitive rejects only after 5 seconds, avoiding hundreds
            // of broker requests inside the 2-minute window.
            DateTime last = longLeg ? e.LastLongAttemptUtc : e.LastShortAttemptUtc;
            if (last != DateTime.MinValue && (utc - last).TotalSeconds < 5)
                return;

            if (longLeg)
                e.LastLongAttemptUtc = utc;
            else
                e.LastShortAttemptUtc = utc;

            string label = longLeg ? LongLabel(e) : ShortLabel(e);
            double stopPips = distance / e.Symbol.PipSize;

            TradeResult result = _bot.ExecuteMarketOrder(type, e.SymbolName, volume, label, stopPips, null);

            if (result != null && result.IsSuccessful && result.Position != null)
            {
                GuardOwnStops(e, utc, true);
                bool withinRisk = CheckActualFixedStopRisk(e);

                if (longLeg)
                    e.EntryLongCount++;
                else
                    e.EntryShortCount++;

                if (longLeg)
                    e.LastLongEntryDay = today;
                else
                    e.LastShortEntryDay = today;

                if (e.LogEvents)
                    _bot.Print($"GOTOBI {e.DisplayName} ENTER | {label} | jst={jst:yyyy.MM.dd HH:mm} | " +
                               $"utc={utc:yyyy.MM.dd HH:mm} | volume={result.Position.VolumeInUnits} | " +
                               $"entry={result.Position.EntryPrice} | sl={result.Position.StopLoss} | " +
                               $"spread={spreadValue:F2}{(fxPair ? "pips" : "bps")}");

                if (!withinRisk)
                    _bot.Print($"GOTOBI {e.DisplayName} RISK_ALERT | {label} | risk cap enforced by emergency exit request");
            }
            else
            {
                e.EntryFailCount++;
                _bot.Print($"GOTOBI {e.DisplayName} ENTRY_UNCONFIRMED | {label} | jst={jst:yyyy.MM.dd HH:mm} | " +
                           $"requested={volume} | error={result?.Error}");
                GuardOwnStops(e, utc, true);
            }
        }

        private void LogLegSkip(Engine e, bool isLong, int day, string reason)
        {
            if (isLong)
            {
                if (e.LastLongSkipDay == day)
                    return;
                e.LastLongSkipDay = day;
                e.SkipLongCount++;
            }
            else
            {
                if (e.LastShortSkipDay == day)
                    return;
                e.LastShortSkipDay = day;
                e.SkipShortCount++;
            }

            if (e.LogEvents)
                _bot.Print($"GOTOBI {e.DisplayName} SKIP | date={day} | leg={(isLong ? "L" : "S")} | reason={reason}");
        }

        // ------------------------------------------------------------------
        // Risk sizing / post-fill enforcement
        // ------------------------------------------------------------------

        /// <summary>
        /// Gross price-to-SL risk in the account currency. USDJPY uses the
        /// validated base=account path: volume * |entry-sl| / sl. Other
        /// symbols convert the quote-currency P&amp;L with a live conversion
        /// symbol (e.g. JPN225 via inverse USDJPY); PipValue is only a fallback
        /// because it is fixed at bot start.
        /// </summary>
        private double ComputeRisk(Engine e, TradeType type, double volume, double entry, double sl)
        {
            double distance = Math.Abs(entry - sl);
            if (distance <= 0)
                return double.MaxValue;

            string account = _bot.Account.Asset.Name;
            string quote = QuoteAssetName(e);
            string baseAsset = BaseAssetName(e);

            if (string.Equals(quote, account, StringComparison.OrdinalIgnoreCase))
                return volume * distance;
            if (string.Equals(baseAsset, account, StringComparison.OrdinalIgnoreCase))
                return sl > 0 ? volume * distance / sl : double.MaxValue;

            double rate = QuoteToAccountRate(e, true);
            if (rate <= 0)
                return double.MaxValue;
            return volume * distance * rate;
        }

        private double RiskPerUnit(Engine e, TradeType type, double entry, double sl, double distance)
        {
            string account = _bot.Account.Asset.Name;
            string quote = QuoteAssetName(e);
            string baseAsset = BaseAssetName(e);

            if (string.Equals(quote, account, StringComparison.OrdinalIgnoreCase))
                return distance;
            if (string.Equals(baseAsset, account, StringComparison.OrdinalIgnoreCase))
                return sl > 0 ? distance / sl : 0;

            double rate = QuoteToAccountRate(e, true);
            return rate > 0 ? distance * rate : 0;
        }

        private double RiskSizedVolume(Engine e, TradeType type, double entry, double sl, double distance)
        {
            double vmin = e.Symbol.VolumeInUnitsMin;
            double vmax = e.Symbol.VolumeInUnitsMax;
            double step = e.Symbol.VolumeInUnitsStep;
            if (vmin <= 0 || vmax < vmin || step <= 0)
                return 0;

            double desired;
            double riskBudget;

            if (e.RiskMode == GotobiRiskMode.FixedUsdRisk)
            {
                riskBudget = e.FixedRiskUsd;
                if (_bot.Account.Balance < riskBudget || _bot.Account.Equity <= 0)
                {
                    _bot.Print($"GOTOBI {e.DisplayName} RISK_REJECT | budget={riskBudget:F2} exceeds available balance/equity validity");
                    return 0;
                }

                double riskPerUnit = RiskPerUnit(e, type, entry, sl, distance);
                if (riskPerUnit <= 0)
                    return 0;
                desired = riskBudget / riskPerUnit;
            }
            else if (e.RiskMode == GotobiRiskMode.PercentRisk)
            {
                riskBudget = _bot.Account.Equity * e.RiskPercent / 100.0;
                if (riskBudget <= 0)
                    return 0;

                double riskPerUnit = RiskPerUnit(e, type, entry, sl, distance);
                if (riskPerUnit <= 0)
                    return 0;
                desired = riskBudget / riskPerUnit;
            }
            else
            {
                riskBudget = 0;
                desired = e.Lots * e.Symbol.LotSize;
            }

            if (desired < vmin - 1e-9)
                return 0; // Never force min volume when it breaches the risk ceiling.

            desired = Math.Min(desired, vmax);
            double volume = vmin + Math.Floor((desired - vmin) / step + 1e-9) * step;
            volume = Math.Round(volume, 8);

            if (volume < vmin - 1e-9 || volume > vmax + 1e-9)
                return 0;

            // Recompute at the actual permissible step. Monetary risk is GROSS:
            // slippage, gaps, swap and commissions are not covered by a price SL.
            if (e.RiskMode != GotobiRiskMode.FixedLots)
            {
                for (int j = 0; j < 1000; j++)
                {
                    double risk = ComputeRisk(e, type, volume, entry, sl);
                    if (risk <= riskBudget + 0.005)
                        break;
                    volume = Math.Round(volume - step, 8);
                    if (volume < vmin - 1e-9)
                        return 0;
                }
                if (ComputeRisk(e, type, volume, entry, sl) > riskBudget + 0.005)
                    return 0;
            }

            double margin = e.Symbol.GetEstimatedMargin(type, volume);
            if (margin > _bot.Account.FreeMargin + 0.001)
            {
                _bot.Print($"GOTOBI {e.DisplayName} MARGIN_SKIP | required={margin:F2} | free={_bot.Account.FreeMargin:F2}");
                return 0;
            }

            return volume;
        }

        /// <summary>
        /// v1.02 post-fill risk enforcement: reprice stop risk using the
        /// CONFIRMED position's actual entry and volume; trim by whole broker
        /// steps if needed, otherwise emergency-close. Never widen the SL.
        /// </summary>
        private bool CheckActualFixedStopRisk(Engine e)
        {
            if (e.RiskMode != GotobiRiskMode.FixedUsdRisk)
                return true;

            bool allWithin = true;
            int ownedPositions = 0;

            foreach (Position snapshot in _bot.Positions.ToArray())
            {
                if (!string.Equals(snapshot.SymbolName, e.SymbolName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (snapshot.Label != LongLabel(e) && snapshot.Label != ShortLabel(e))
                    continue;

                ownedPositions++;
                bool compliant = false;
                bool trimmed = false;
                double lastRisk = 0;

                // Eight measured trims is an upper bound, not a repeat-on-every-tick loop.
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    Position live = _bot.Positions.FindById(snapshot.Id);
                    if (live == null)
                        break;

                    double? sl = live.StopLoss;
                    bool validSl = sl.HasValue && sl.Value > 0 &&
                                   (live.TradeType == TradeType.Buy
                                       ? sl.Value < live.EntryPrice
                                       : sl.Value > live.EntryPrice);

                    double risk = validSl
                        ? ComputeRisk(e, live.TradeType, live.VolumeInUnits, live.EntryPrice, sl.Value)
                        : 0;
                    lastRisk = risk;

                    if (validSl && risk <= e.FixedRiskUsd + 0.005)
                    {
                        compliant = true;
                        if (trimmed)
                            e.RiskTrimmedPositions++;
                        if (e.LogEvents)
                            _bot.Print($"GOTOBI {e.DisplayName} POSTFILL_RISK_OK | id={live.Id} | volume={live.VolumeInUnits} | " +
                                       $"gross_risk={risk:F2} | limit={e.FixedRiskUsd:F2} | trimmed={(trimmed ? 1 : 0)}");
                        break;
                    }

                    // An unpriceable/missing SL must never be made acceptable by rounding.
                    if (!validSl)
                        break;

                    double vmin = e.Symbol.VolumeInUnitsMin;
                    double step = e.Symbol.VolumeInUnitsStep;
                    if (vmin <= 0 || step <= 0 || live.VolumeInUnits <= vmin + 1e-8)
                        break;

                    // Aim for 98% of the CAP only when a post-fill trim is needed.
                    double wanted = live.VolumeInUnits * (e.FixedRiskUsd * 0.98 / risk);
                    if (wanted < vmin - 1e-8)
                        break;

                    double target = vmin + Math.Floor((wanted - vmin) / step + 1e-9) * step;
                    target = Math.Round(target, 8);
                    if (target >= live.VolumeInUnits - 1e-8)
                        target = Math.Round(live.VolumeInUnits - step, 8);
                    if (target < vmin - 1e-8 || target >= live.VolumeInUnits - 1e-8)
                        break;

                    double cut = Math.Round(live.VolumeInUnits - target, 8);
                    double before = live.VolumeInUnits;
                    TradeResult result = _bot.ClosePosition(live, cut);
                    bool confirmed = result != null && result.IsSuccessful;

                    if (confirmed)
                    {
                        trimmed = true;
                        e.RiskTrimTransactions++;
                        _bot.Print($"GOTOBI {e.DisplayName} RISK_TRIM | id={live.Id} | before={before} | cut_requested={cut} | " +
                                   $"pre_trim_SL_risk={risk:F2} | limit={e.FixedRiskUsd:F2}");
                        continue;
                    }

                    _bot.Print($"GOTOBI {e.DisplayName} RISK_TRIM_UNCONFIRMED | id={live.Id} | before={before} | " +
                               $"requested_cut={cut} | error={result?.Error}");
                    break;
                }

                if (compliant)
                    continue;

                allWithin = false;
                Position still = _bot.Positions.FindById(snapshot.Id);

                // If minimum volume cannot satisfy the ceiling, risk is
                // unpriceable, or trims failed, fail closed rather than holding risk.
                if (still != null)
                {
                    _bot.Print($"GOTOBI {e.DisplayName} POSTFILL_RISK_FAIL | id={still.Id} | volume={still.VolumeInUnits} | " +
                               $"gross_risk={lastRisk:F2} | limit={e.FixedRiskUsd:F2} | action=EMERGENCY_CLOSE");
                    TradeResult result = _bot.ClosePosition(still);
                    if (result != null && result.IsSuccessful)
                        e.RiskEmergencyCloses++;
                    else
                        _bot.Print($"GOTOBI {e.DisplayName} POSTFILL_RISK_CLOSE_UNCONFIRMED | id={still.Id} | error={result?.Error}");
                }
                else
                {
                    e.RiskEmergencyCloses++;
                    _bot.Print($"GOTOBI {e.DisplayName} RISK_POSITION_GONE | id={snapshot.Id} | after_partial_reduction");
                }
            }

            if (ownedPositions == 0)
            {
                _bot.Print($"GOTOBI {e.DisplayName} POSTFILL_RISK_FAIL | no position after entry confirmation");
                return false;
            }

            return allWithin;
        }

        // ------------------------------------------------------------------
        // Diagnostics (logging only; no trade decisions)
        // ------------------------------------------------------------------

        private void AuditPriorEventOnDayChange(Engine e, DateTime jst)
        {
            int today = Ymd(jst);
            int previous = e.LastObservedEventDay;
            if (previous == 0 || previous == today)
                return;

            if (e.Legs != GotobiLegs.ShortOnly && e.LastLongMissedDay != previous &&
                !HasPriorEntry(e, previous, true))
            {
                _bot.Print($"GOTOBI {e.DisplayName} WINDOW_MISSED_NO_TICKS | day={previous} | leg=L | diagnosed_on={today}");
                e.LastLongMissedDay = previous;
            }

            if (e.Legs != GotobiLegs.LongOnly && e.LastShortMissedDay != previous &&
                !HasPriorEntry(e, previous, false))
            {
                _bot.Print($"GOTOBI {e.DisplayName} WINDOW_MISSED_NO_TICKS | day={previous} | leg=S | diagnosed_on={today}");
                e.LastShortMissedDay = previous;
            }

            e.LastObservedEventDay = 0;
        }

        private void AuditMissedEntryWindows(Engine e, DateTime jst)
        {
            int today = Ymd(jst);
            int m = jst.Hour * 60 + jst.Minute;
            int longStart = e.LongHourJst * 60 + e.LongMinuteJst;
            int fixing = e.FixHourJst * 60 + e.FixMinuteJst;

            if (e.Legs != GotobiLegs.ShortOnly && m > longStart + e.EntryGraceMinutes &&
                e.LastLongMissedDay != today)
            {
                e.LastLongMissedDay = today;
                if (!HasPriorEntry(e, today, true))
                    _bot.Print($"GOTOBI {e.DisplayName} WINDOW_MISSED | day={today} | leg=L | " +
                               $"deadline={(longStart + e.EntryGraceMinutes) / 60:00}:{(longStart + e.EntryGraceMinutes) % 60:00}_JST");
            }

            if (e.Legs != GotobiLegs.LongOnly && m > fixing + e.EntryGraceMinutes &&
                e.LastShortMissedDay != today)
            {
                e.LastShortMissedDay = today;
                if (!HasPriorEntry(e, today, false))
                    _bot.Print($"GOTOBI {e.DisplayName} WINDOW_MISSED | day={today} | leg=S | " +
                               $"deadline={(fixing + e.EntryGraceMinutes) / 60:00}:{(fixing + e.EntryGraceMinutes) % 60:00}_JST");
            }
        }

        // ------------------------------------------------------------------
        // Optional pre-fix rise filter (RequireRiseForShort)
        // ------------------------------------------------------------------

        private bool HasPreFixRise(Engine e, DateTime jst)
        {
            if (!TryGetM1Open(e, jst.Date.AddHours(e.LongHourJst).AddMinutes(e.LongMinuteJst), out double from) ||
                !TryGetM1Open(e, jst.Date.AddHours(9), out double to))
            {
                _bot.Print($"GOTOBI {e.DisplayName} SKIP_SHORT | pre-fix M1 price missing");
                return false;
            }
            return to > from;
        }

        private bool TryGetM1Open(Engine e, DateTime jstTime, out double open)
        {
            open = 0;
            if (e.M1Bars == null)
                e.M1Bars = _bot.MarketData.GetBars(TimeFrame.Minute, e.SymbolName);
            if (e.M1Bars == null)
                return false;

            // cTrader bars are in the robot timezone (UTC); JST = UTC+9.
            DateTime target = jstTime.AddHours(-9);
            int start = Math.Max(0, e.M1Bars.Count - 30);
            for (int i = e.M1Bars.Count - 1; i >= start; i--)
            {
                DateTime openTime = e.M1Bars.OpenTimes[i];
                if (openTime == target)
                {
                    open = e.M1Bars.OpenPrices[i];
                    return true;
                }
                if (openTime < target)
                    break;
            }
            return false;
        }

        // ------------------------------------------------------------------
        // Quote-currency conversion
        // ------------------------------------------------------------------

        private string QuoteAssetName(Engine e)
        {
            return e.Symbol != null && e.Symbol.QuoteAsset != null ? e.Symbol.QuoteAsset.Name : string.Empty;
        }

        private string BaseAssetName(Engine e)
        {
            return e.Symbol != null && e.Symbol.BaseAsset != null ? e.Symbol.BaseAsset.Name : string.Empty;
        }

        private static readonly HashSet<string> CurrencyCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "USD", "EUR", "GBP", "JPY", "CHF", "AUD", "NZD", "CAD",
            "SGD", "HKD", "NOK", "SEK", "DKK", "PLN", "CZK", "HUF",
            "TRY", "ZAR", "MXN", "CNH", "CNY"
        };

        private bool IsFxPair(Engine e)
        {
            string description = e.Symbol != null ? (e.Symbol.Description ?? string.Empty) : string.Empty;
            if (description.IndexOf("Index", StringComparison.OrdinalIgnoreCase) >= 0 ||
                description.IndexOf("Futures", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            return CurrencyCodes.Contains(BaseAssetName(e)) && CurrencyCodes.Contains(QuoteAssetName(e));
        }

        /// <summary>
        /// Broker-neutral Japan-index detection. Uses the quote asset first
        /// (JP225.cash exposes JPY), then name/description tokens for brokers
        /// that do not model an index quote asset. No exact symbol name is
        /// required, so JP225, JPN225, JAPAN225, NIKKEI225, JPX, NKY, etc.
        /// all resolve the same way.
        /// </summary>
        private bool IsJapanIndexLike(Engine e)
        {
            string text = ((e.SymbolName ?? string.Empty) + " " +
                           (e.Symbol != null ? (e.Symbol.Description ?? string.Empty) : string.Empty))
                          .ToUpperInvariant();

            if (text.Contains("JAPAN") ||
                text.Contains("NIKKEI") ||
                text.Contains("JPX") ||
                text.Contains("TOPIX") ||
                text.Contains("NKY") ||
                text.Contains("JPN225") ||
                text.Contains("JP225") ||
                text.Contains("JAPAN225"))
                return true;

            return !IsFxPair(e) &&
                   QuoteAssetName(e).IndexOf("JPY", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool IsJpyExposure(Engine e)
        {
            if (IsJapanIndexLike(e))
                return true;
            if (e.SymbolName.IndexOf("JPY", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (BaseAssetName(e).IndexOf("JPY", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return QuoteAssetName(e).IndexOf("JPY", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private string SpreadCapDescription(Engine e)
        {
            return IsFxPair(e)
                ? $"{e.MaxSpreadPips:F2} pips"
                : $"{e.MaxSpreadBps:F2} bps";
        }

        private bool IsMarketOpen(Engine e)
        {
            try
            {
                return e.Symbol.MarketHours == null || e.Symbol.MarketHours.IsOpened();
            }
            catch
            {
                // Never let a market-hours lookup failure block a valid entry.
                return true;
            }
        }

        private void ResolveQuoteConversion(Engine e)
        {
            string account = _bot.Account.Asset.Name;
            string quote = QuoteAssetName(e);

            // Some index symbols do not expose a quote asset. If this is a
            // Japan index, assume JPY so the dynamic USDJPY conversion is used.
            if (quote.Length == 0 && IsJapanIndexLike(e))
                quote = "JPY";

            // Unknown quote assets fall through to the PipValue fallback
            // instead of being mistaken for the account currency.
            e.QuoteToAccountIdentity = quote.Length > 0 &&
                string.Equals(quote, account, StringComparison.OrdinalIgnoreCase);
            e.QuoteToAccountSymbol = null;
            e.QuoteToAccountInverse = false;

            if (!e.QuoteToAccountIdentity)
            {
                // Prefer the conventional market pair first so GetSymbol does
                // not log a spurious error for pairs like JPYUSD.
                bool preferInverse =
                    (string.Equals(quote, "JPY", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(account, "JPY", StringComparison.OrdinalIgnoreCase)) ||
                    (string.Equals(quote, "USD", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(account, "USD", StringComparison.OrdinalIgnoreCase));

                Symbol first = TryGetSymbol(preferInverse ? account + quote : quote + account);
                if (first != null)
                {
                    e.QuoteToAccountSymbol = first;
                    e.QuoteToAccountInverse = preferInverse;
                }
                else
                {
                    Symbol second = TryGetSymbol(preferInverse ? quote + account : account + quote);
                    if (second != null)
                    {
                        e.QuoteToAccountSymbol = second;
                        e.QuoteToAccountInverse = !preferInverse;
                    }
                }
            }

            // PipValue is fixed at bot start, so it is only a last-resort
            // fallback. Prefer the live conversion symbol above.
            double pipValue = e.Symbol.PipValue;
            double pipSize = e.Symbol.PipSize;
            e.FallbackQuoteToAccountRate = pipValue > 0 && pipSize > 0 ? pipValue / pipSize : 0;

            if (!e.QuoteToAccountIdentity && e.QuoteToAccountSymbol == null && e.FallbackQuoteToAccountRate <= 0)
                _bot.Print($"GOTOBI {e.DisplayName} INIT_WARN | no quote-to-account conversion for quote={quote} | account={account}");
        }

        private double QuoteToAccountRate(Engine e, bool conservative)
        {
            if (e.QuoteToAccountIdentity)
                return 1.0;

            if (e.QuoteToAccountSymbol != null)
            {
                double bid = e.QuoteToAccountSymbol.Bid;
                double ask = e.QuoteToAccountSymbol.Ask;
                if (bid > 0 && ask > 0)
                {
                    if (e.QuoteToAccountInverse)
                        return 1.0 / (conservative ? bid : ask);
                    return conservative ? ask : bid;
                }
            }

            return e.FallbackQuoteToAccountRate;
        }

        private string QuoteToAccountDescription(Engine e)
        {
            if (e.QuoteToAccountIdentity)
                return "identity";
            if (e.QuoteToAccountSymbol != null)
                return (e.QuoteToAccountInverse ? "inverse:" : "direct:") + e.QuoteToAccountSymbol.Name;
            if (e.FallbackQuoteToAccountRate > 0)
                return $"pipvalue:{e.FallbackQuoteToAccountRate:F8}";
            return "none";
        }
    }
}
