
#region Using declarations
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NinjaTrader.Cbi;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;
using NinjaTrader.NinjaScript.Strategies;
#endregion
 
// =====================================================================================
// ApexORBScalp
// -------------------------------------------------------------------------------------
// Regime-filtered opening range breakout scalp, built for an Apex Trader Funding
// 50K Performance Account (EOD trailing drawdown, $500/day personal profit goal).
//
// LOGIC
//   1. Build an opening range (default 5 min) from session open.
//   2. Only take breakouts above/below that range when:
//        - price is on the correct side of VWAP (regime filter)
//        - VWAP itself is sloping in the breakout direction (avoids fading chop)
//        - breakout bar's volume clears a multiple of recent average volume
//   3. Only ONE position at a time (EntriesPerDirection = 1). No adding, no averaging.
//   4. Position size is derived from a fixed dollar-risk-per-trade input and the
//      stop distance, so risk per trade is constant across ES/MES/NQ/MNQ despite
//      their different point values.
//   5. Hard daily guardrails: stop trading for the day once DailyProfitTarget or
//      DailyLossLimit is hit, or once MaxTradesPerDay is reached, or once
//      NoNewEntriesAfterMinutes (minutes since session open) has elapsed.
//   6. Absolute-time flatten safety net ahead of Apex's no-overnight / 4:59 PM ET
//      close-out rule (see FlattenTime input -- YOU MUST VERIFY THIS AGAINST YOUR
//      CHART'S TIME ZONE, see notes at bottom of file).
//
// THIS IS A STARTING FRAMEWORK, NOT A FINISHED EDGE. Backtest and Sim/paper trade
// extensively before ever attaching this to a live or funded Apex account. Nothing
// here is financial advice, and no rule set guarantees hitting $500/day.
// =====================================================================================
 
namespace NinjaTrader.NinjaScript.Strategies
{
    public class ApexORBScalp : Strategy
    {
        // ---- internal state -----------------------------------------------------
        private DateTime sessionStartTime;
        private double orHigh;
        private double orLow;
        private bool orComplete;
        private bool tradingHaltedForDay;
        private string haltReason = string.Empty;
 
        private VWAP vwap;
        private ATR atr;
 
        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Regime-filtered ORB scalp sized for an Apex 50K account ($2,500 trailing drawdown, $500/day target).";
                Name = "ApexORBScalp";
                Calculate = Calculate.OnBarClose;
                EntriesPerDirection = 1;
                EntryHandling = EntryHandling.AllEntries;
                IsExitOnSessionCloseStrategy = true;
                ExitOnSessionCloseSeconds = 60;
                IsFillLimitOnTouch = false;
                MaximumBarsLookBack = MaximumBarsLookBack.TwoHundredFiftySix;
                OrderFillResolution = OrderFillResolution.Standard;
                Slippage = 0;
                StartBehavior = StartBehavior.WaitUntilFlat;
                TimeInForce = TimeInForce.Gtc;
                TraceOrders = false;
                RealtimeErrorHandling = RealtimeErrorHandling.StopCancelClose;
                StopTargetHandling = StopTargetHandling.PerEntryExecution;
                BarsRequiredToTrade = 30;
                IsInstantiatedOnEachOptimizationIteration = true;
 
                // ---- Opening range / session ----
                OpeningRangeMinutes = 5;
                NoNewEntriesAfterMinutes = 90;      // stop taking NEW trades 90 min after session open
                FlattenTime = new TimeSpan(15, 55, 0); // SEE NOTES: verify vs your chart's time zone
 
                // ---- Apex 50K risk guardrails ----
                DailyProfitTarget = 500;
                DailyLossLimit = 300;
                MaxTradesPerDay = 3;
                RiskPerTradeDollars = 125;
                MaxContracts = 3;
 
                // ---- Setup filters ----
                MinStopPoints = 3;
                MaxStopPoints = 15;
                RewardMultiple = 1.5;
                VolumeAvgPeriod = 20;
                VolumeMultiplier = 1.5;
                EnableLogging = true;
            }
            else if (State == State.Configure)
            {
            }
            else if (State == State.DataLoaded)
            {
                vwap = VWAP();
                atr = ATR(14);
                AddChartIndicator(vwap);
            }
        }
 
        protected override void OnBarUpdate()
        {
            if (CurrentBar < BarsRequiredToTrade)
                return;
 
            // ---- new session bookkeeping ----
            if (Bars.IsFirstBarOfSession)
            {
                sessionStartTime = Time[0];
                orHigh = double.MinValue;
                orLow = double.MaxValue;
                orComplete = false;
                tradingHaltedForDay = false;
                haltReason = string.Empty;
            }
 
            double minutesSinceOpen = (Time[0] - sessionStartTime).TotalMinutes;
 
            // ---- absolute-time flatten safety net (verify FlattenTime, see notes) ----
            if (Time[0].TimeOfDay >= FlattenTime)
            {
                if (Position.MarketPosition != MarketPosition.Flat)
                {
                    if (Position.MarketPosition == MarketPosition.Long)
                        ExitLong("EOD Flatten", "ORLong");
                    else
                        ExitShort("EOD Flatten", "ORShort");
                    Log("Flatten: end-of-day safety exit triggered.");
                }
                return;
            }
 
            // ---- build the opening range ----
            if (minutesSinceOpen <= OpeningRangeMinutes)
            {
                orHigh = Math.Max(orHigh, High[0]);
                orLow = Math.Min(orLow, Low[0]);
                return;
            }
            else if (!orComplete)
            {
                orComplete = true;
                Log(string.Format("Opening range set: High={0} Low={1} Range={2:0.00}", orHigh, orLow, orHigh - orLow));
            }
 
            if (!orComplete || orHigh <= orLow)
                return;
 
            // ---- daily guardrails ----
            double dailyPnL = GetDailyRealizedPnL(Time[0].Date);
            int tradesToday = GetTradesToday(Time[0].Date);
 
            if (!tradingHaltedForDay)
            {
                if (dailyPnL >= DailyProfitTarget)
                {
                    tradingHaltedForDay = true;
                    haltReason = "daily profit target hit";
                }
                else if (dailyPnL <= -DailyLossLimit)
                {
                    tradingHaltedForDay = true;
                    haltReason = "daily loss limit hit";
                }
                else if (tradesToday >= MaxTradesPerDay)
                {
                    tradingHaltedForDay = true;
                    haltReason = "max trades per day reached";
                }
 
                if (tradingHaltedForDay)
                    Log(string.Format("Trading halted for the day: {0} (PnL={1:C}, trades={2})", haltReason, dailyPnL, tradesToday));
            }
 
            if (tradingHaltedForDay)
                return;
 
            // no new entries after the cutoff, but existing position (if any) is still managed by stop/target
            if (minutesSinceOpen > NoNewEntriesAfterMinutes)
                return;
 
            if (Position.MarketPosition != MarketPosition.Flat)
                return;
 
            if (CurrentBar < VolumeAvgPeriod + 5)
                return;
 
            // ---- regime + volume filters ----
            double vwapNow = vwap[0];
            double vwapPrior = vwap[5];
            double avgVol = SMA(Volume(), VolumeAvgPeriod)[1];
            bool volumeConfirmed = Volume[0] > VolumeMultiplier * avgVol;
 
            bool longSetup = Close[0] > orHigh
                              && Close[0] > vwapNow
                              && vwapNow > vwapPrior
                              && volumeConfirmed;
 
            bool shortSetup = Close[0] < orLow
                               && Close[0] < vwapNow
                               && vwapNow < vwapPrior
                               && volumeConfirmed;
 
            if (!longSetup && !shortSetup)
                return;
 
            double orRangePoints = orHigh - orLow;
            double stopPoints = Math.Max(MinStopPoints, Math.Min(MaxStopPoints, orRangePoints));
            int stopTicks = Math.Max(1, (int)Math.Round(stopPoints / TickSize));
            int targetTicks = Math.Max(stopTicks + 1, (int)Math.Round(stopTicks * RewardMultiple));
 
            double dollarRiskPerContract = stopTicks * TickSize * Instrument.MasterInstrument.PointValue;
            int contracts = dollarRiskPerContract > 0
                ? Math.Max(1, Math.Min(MaxContracts, (int)Math.Floor(RiskPerTradeDollars / dollarRiskPerContract)))
                : 1;
 
            if (longSetup)
            {
                SetStopLoss("ORLong", CalculationMode.Ticks, stopTicks, false);
                SetProfitTarget("ORLong", CalculationMode.Ticks, targetTicks, false);
                EnterLong(contracts, "ORLong");
                Log(string.Format("LONG entry: {0} contracts, stop {1} ticks, target {2} ticks (risk ~{3:C})",
                    contracts, stopTicks, targetTicks, contracts * dollarRiskPerContract));
            }
            else if (shortSetup)
            {
                SetStopLoss("ORShort", CalculationMode.Ticks, stopTicks, false);
                SetProfitTarget("ORShort", CalculationMode.Ticks, targetTicks, false);
                EnterShort(contracts, "ORShort");
                Log(string.Format("SHORT entry: {0} contracts, stop {1} ticks, target {2} ticks (risk ~{3:C})",
                    contracts, stopTicks, targetTicks, contracts * dollarRiskPerContract));
            }
        }
 
        // ---- helpers ----------------------------------------------------------
 
        private double GetDailyRealizedPnL(DateTime sessionDate)
        {
            double pnl = 0;
            for (int i = 0; i < SystemPerformance.AllTrades.Count; i++)
            {
                Trade t = SystemPerformance.AllTrades[i];
                if (t.Exit.Time.Date == sessionDate.Date)
                    pnl += t.ProfitCurrency;
            }
            return pnl;
        }
 
        private int GetTradesToday(DateTime sessionDate)
        {
            int count = 0;
            for (int i = 0; i < SystemPerformance.AllTrades.Count; i++)
            {
                Trade t = SystemPerformance.AllTrades[i];
                if (t.Entry.Time.Date == sessionDate.Date)
                    count++;
            }
            return count;
        }
 
        private void Log(string message)
        {
            if (EnableLogging)
                Print(string.Format("{0} | {1} | {2}", Time[0], Instrument.FullName, message));
        }
 
        #region Properties
 
        [NinjaScriptProperty]
        [Range(1, 30)]
        [Display(Name = "Opening Range (minutes)", GroupName = "1. Opening Range / Session", Order = 1)]
        public int OpeningRangeMinutes { get; set; }
 
        [NinjaScriptProperty]
        [Range(15, 300)]
        [Display(Name = "No New Entries After (minutes since open)", GroupName = "1. Opening Range / Session", Order = 2)]
        public int NoNewEntriesAfterMinutes { get; set; }
 
        [NinjaScriptProperty]
        [Display(Name = "Flatten Time (VERIFY vs chart time zone)", GroupName = "1. Opening Range / Session", Order = 3)]
        public TimeSpan FlattenTime { get; set; }
 
        [NinjaScriptProperty]
        [Range(50, 5000)]
        [Display(Name = "Daily Profit Target ($)", GroupName = "2. Apex Risk Guardrails", Order = 1)]
        public double DailyProfitTarget { get; set; }
 
        [NinjaScriptProperty]
        [Range(50, 5000)]
        [Display(Name = "Daily Loss Limit ($)", GroupName = "2. Apex Risk Guardrails", Order = 2)]
        public double DailyLossLimit { get; set; }
 
        [NinjaScriptProperty]
        [Range(1, 20)]
        [Display(Name = "Max Trades Per Day", GroupName = "2. Apex Risk Guardrails", Order = 3)]
        public int MaxTradesPerDay { get; set; }
 
        [NinjaScriptProperty]
        [Range(10, 2000)]
        [Display(Name = "Risk Per Trade ($)", GroupName = "2. Apex Risk Guardrails", Order = 4)]
        public double RiskPerTradeDollars { get; set; }
 
        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Max Contracts", GroupName = "2. Apex Risk Guardrails", Order = 5)]
        public int MaxContracts { get; set; }
 
        [NinjaScriptProperty]
        [Range(0.5, 50)]
        [Display(Name = "Min Stop (points)", GroupName = "3. Setup Filters", Order = 1)]
        public double MinStopPoints { get; set; }
 
        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Max Stop (points)", GroupName = "3. Setup Filters", Order = 2)]
        public double MaxStopPoints { get; set; }
 
        [NinjaScriptProperty]
        [Range(0.5, 10)]
        [Display(Name = "Reward Multiple (x stop)", GroupName = "3. Setup Filters", Order = 3)]
        public double RewardMultiple { get; set; }
 
        [NinjaScriptProperty]
        [Range(5, 100)]
        [Display(Name = "Volume Avg Period", GroupName = "3. Setup Filters", Order = 4)]
        public int VolumeAvgPeriod { get; set; }
 
        [NinjaScriptProperty]
        [Range(1.0, 5.0)]
        [Display(Name = "Volume Multiplier", GroupName = "3. Setup Filters", Order = 5)]
        public double VolumeMultiplier { get; set; }
 
        [NinjaScriptProperty]
        [Display(Name = "Enable Logging (Output window)", GroupName = "4. Diagnostics", Order = 1)]
        public bool EnableLogging { get; set; }
 
        #endregion
    }
}
 
// =====================================================================================
// SETUP NOTES -- READ BEFORE USE
// =====================================================================================
// 1. TIME ZONE: NinjaTrader's Time[0] uses whatever time zone your chart/instrument is
//    set to (often the exchange's local time, e.g. Central for CME Globex products,
//    unless you've overridden it). FlattenTime is compared directly against
//    Time[0].TimeOfDay. Apex requires flat by 4:59 PM ET with NO overnight positions.
//    Before using this live/sim, open the Output window, watch the "Flatten" log line
//    fire, and confirm the wall-clock time it fires at is a few minutes BEFORE
//    4:59 PM ET. Adjust FlattenTime until it lines up. This is the single most
//    important thing to verify -- getting it wrong risks an account violation.
//
// 2. INSTRUMENT SETUP: attach this strategy separately to an ES/MES chart and a
//    NQ/MNQ chart. Because position sizing is derived from RiskPerTradeDollars and
//    the live stop distance (via Instrument.MasterInstrument.PointValue), you do not
//    need separate code per instrument -- but you SHOULD tune MinStopPoints/
//    MaxStopPoints per instrument, since NQ's point value and typical range are much
//    larger than ES's. Start conservative (MaxContracts = 1-2) on NQ/MNQ.
//
// 3. APEX 50K PARAMETERS ENCODED (verify against your live dashboard before trading --
//    Apex updated its rule set on March 1, 2026 under "Apex 4.0" and terms can change):
//      - $2,500 trailing/EOD drawdown on the 50K account
//      - No overnight positions permitted (flat every session)
//      - PA payout consistency rule: no single day > 50% of net profit since last payout
//        (this strategy's $500 daily target + $300 daily stop is sized to keep any one
//        day from dominating a payout period, but YOU still need to track this across
//        the whole payout cycle -- the code only manages a single trading day)
//    RiskPerTradeDollars ($125 default) and DailyLossLimit ($300 default) together are
//    sized to leave meaningful buffer under the $2,500 trailing drawdown even after a
//    string of losing days -- but no code can guarantee you won't breach it. Treat the
//    defaults as a starting point, not a promise.
//
// 4. BACKTEST / SIM FIRST: run this on historical data, then on Sim / Apex evaluation
//    (never a funded PA) for at least several weeks before considering it "reliable."
//    Track win rate, average R, and max consecutive losing days against the numbers
//    assumed above (roughly 45%+ win rate at 1:1.5 R:R to clear $500/day net of
//    commissions across ~3 trades). If your live stats don't support the daily target,
//    lower DailyProfitTarget rather than loosening the entry filters.
//
// 5. NOT FINANCIAL ADVICE. This is a rules framework for you to test, adjust, and
//    validate with your own data -- not a guaranteed income strategy.
// =====================================================================================
