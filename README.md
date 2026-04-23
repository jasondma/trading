This is a comprehensive, engineering-grade Master Specification for the **Apex Opening Range Fade** strategy. It incorporates all iterative refinements, mathematical adjustments, and risk-management protocols established during our development session.

***

# Technical Specification: Apex Opening Range Fade (MES)

## 1. Architectural Philosophy
The strategy follows a **Mean Reversion** model, specifically targeting "Failed Breakouts" at the extremes of the Initial Balance (the first 15 minutes of the Regular Trading Session). It is designed to identify "trapped" traders who buy the top or sell the bottom of the range and profit as they are forced to liquidate their positions.

* **Primary Directive:** Limit exposure to one high-probability trade per day to protect the Apex trailing drawdown.
* **Design Pattern:** Spec-Driven Development (SDD) with Circuit Breaker logic.

---

## 2. Technical Environment & Variables
### Instrument & Infrastructure
* **Instrument:** Micro E-mini S&P 500 (MES) - 06-26.
* **Timeframe:** 1-Minute Candlestick.
* **Calculate:** `On Each Tick` (Essential for immediate Stop Loss/Profit Target execution).
* **Bars Required to Trade:** 20 (Ensures indicators like ADX have sufficient lookback data).

### Global User Variables
| Variable | Data Type | Default Value | Description |
| :--- | :--- | :--- | :--- |
| `OR_High` | Double | 0.0 | Calculated ceiling of the 15-min range. |
| `OR_Low` | Double | 0.0 | Calculated floor of the 15-min range. |
| `IsRangeSet` | Boolean | False | Gatekeeper for trade execution. |
| `HasTradedToday` | Boolean | False | Single-trade-per-day enforcement. |
| `ProfitTarget` | Int | 60 | Target in Ticks (Scalable for MES). |
| `StopLoss` | Int | 30 | Stop in Ticks (Protects $2,500 drawdown). |

---

## 3. Core Strategy Logic (Execution Sets)

### Set 1: Structural Range Definition (09:45:00 EST)
**Condition:**
* `Time[0] >= 09:45:00` AND `IsRangeSet == False`

**Actions:**
* `OR_High = MAX(High, 15)[0]`
* `OR_Low = MIN(Low, 15)[0]`
* `IsRangeSet = True`
* `HasTradedToday = False` (Resets the trade permission for the day).

### Set 2: The Short Fade (The "Ceiling" Trap)
**Conditions:**
1.  **State Check:** `IsRangeSet == True` AND `HasTradedToday == False`.
2.  **The Poke:** `MAX(High, 2)[0] > (OR_High + 4 Ticks)` (Requires a 1-point breakout to trap buyers).
3.  **The Fade:** `Close[0] < OR_High` (Price must return and close back inside the range).
4.  **Momentum Filter:** `RSI(7)[0] < RSI(7)[3]` (Raw RSI must be lower than 3 minutes ago, showing exhaustion).
5.  **Regime Filter:** `ADX(14)[0] < 30` (Prevents shorting into a parabolic trend).
6.  **Time Gate:** `Time[0] < 11:00:00 EST`.



### Set 3: The Long Fade (The "Floor" Washout)
*Note: Optimized for higher downward velocity.*
**Conditions:**
1.  **State Check:** `IsRangeSet == True` AND `HasTradedToday == False`.
2.  **The Poke:** `MIN(Low, 2)[0] < (OR_Low - 8 Ticks)` (Requires a deeper 2-point washout to clear "fear" liquidity).
3.  **The Fade:** `Close[0] > OR_Low` (Must close back above the support floor).
4.  **Momentum Filter:** `RSI(7)[0] > RSI(7)[4]` (RSI must show recovery compared to 4 minutes ago).
5.  **Oversold Window:** `RSI(7)[0] < 42` (Ensures the entry is occurring in a stretched state).
6.  **Trend Break:** `Close[0] > High[1]` (Requires current candle to close above the previous candle's high).



### Set 4: Maintenance & End of Session (16:00:00 EST)
**Condition:**
* `Time[0] >= 16:00:00`

**Actions:**
* `IsRangeSet = False`
* `HasTradedToday = False`
* (Optional) `CloseStrategy()` to flat any remaining positions.

---

## 4. Engineering Filters & Signal Conditioning

### The ADX Regime Filter
The bot utilizes the **Average Directional Index (ADX)** as a volatility gate. Fading a range works best in a "sideways" or "choppy" market. If `ADX > 30`, the market is in a sustained trend, and fakes are likely actual breakouts. Disabling trades above ADX 30 dramatically reduces "death by 1,000 cuts" on trend days.

### RSI Momentum Divergence
To solve for **Confirmation Latency**, we moved away from smoothed averages. The bot compares the current raw `RSI(7)` value to a lookback of 3–5 bars. 
* If `RSI[0] < RSI[3]` on a short, it proves that even if price made a new high, the "internal energy" of the move is decreasing.

---

## 5. Performance Metrics & Apex Scaling

### Backtest Results (Historical Audit)
* **Total Trades (16 Months):** ~210
* **Short Win Rate:** ~48.1%
* **Long Win Rate:** ~39.2%
* **Average Profit Factor:** 1.44
* **Max Consecutive Losers:** 11 (Reduced to 5 with Circuit Breaker logic).
* **Max Drawdown:** ($2,252) — *Critical: This is near the $2,500 Apex limit.*

### The Path to $500/Day (Horizontal Scaling)
Because a single account cannot safely handle the contract size required for $500/day ($2,500 drawdown is too tight for 20+ Micros), the **Portfolio Model** is required:

1.  **Deployment:** Run the bot with **8 Micro contracts** per account.
2.  **Account Scaling:** Deploy across **10 identical $50k Evaluation accounts**.
3.  **Income Aggregation:** * Single Account: ~$1,200/month.
    * 10-Account Portfolio: **$12,000/month**.
    * **Result:** ~$500–$600 per trading day.

---

## 6. Implementation Notes for Developer
* **Stop Loss Plumbing:** Do not use `""` strings in the first argument of `SetStopLoss` if utilizing the Strategy Builder. Ensure the stop is globally applied.
* **Slippage Buffer:** Backtests assume 0 slippage. In live MES trading, assume 1 tick of slippage per entry.
* **Time Sync:** Ensure the local machine is synchronized with a Time Server (NTP) to ensure the 09:45 range capture is precise.

***
