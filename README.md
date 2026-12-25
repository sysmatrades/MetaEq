# MetaEq

**A multi-strategy cTrader cBot and MetaTrader 5 Expert Advisor that runs ten independent trading strategies across a portfolio from one chart, with an optional shared risk guard and crash-safe state.**

![C#](https://img.shields.io/badge/C%23-.NET_6-0b8f75?style=for-the-badge&logo=dotnet&logoColor=white)
![Platform](https://img.shields.io/badge/Platform-cTrader_·_MetaTrader_5-04120e?style=for-the-badge)
![License](https://img.shields.io/badge/License-MIT-15c8a0?style=for-the-badge)

> **Project status:** open-sourced and maintained by [SysmaTrades](https://sysmatrades.github.io).

---

## Overview

MetaEq packages a portfolio of rules-based strategies into a single automated trading engine for one account. Each strategy runs on its own rules and positions, while a portfolio-level guard can cap total exposure and protect open profit.

- **Ten independent strategies** in one cBot: CryptoEdge A/B, IVB, Trend Pullback A/B, Breakout A/B, Gotobi, ORB and NAS100 Monday.
- **Risk-based sizing** on entries, with per-strategy parameters, optional fixed risk and trailing stops.
- **Optional portfolio guard** — shared equity risk caps, daily loss limits and duplicate-order guards.
- **Crash-safe persistence** — open positions, daily state and strategy runtime are saved across restarts.
- **Cloud-ready warm-up** — built for cTrader Cloud and tick-accurate backtesting, including the ORB seed workflow.
- **MT5 port included** — `MetaEq.mq5` with the same strategy set, magic-number bank per strategy and global risk layer; `Sets/MetaEq.mt5.set` is a ready-made preset.

A single cTrader (cAlgo) cBot that runs **ten independent strategies side by side** on one account. Everything lives in one file and one cBot class, `cAlgo.Robots.PortfolioBot`. The opening-range logic for ORB is separated into a small, platform-free class, `Orb.Core.OrbStrategy`, so it can be unit tested and compared against the Python/MQL5 reference implementations it was ported from.

If you just want to run the bot, start with [Requirements and installation](#2-requirements-and-installation) and [The reference set file](#13-the-reference-set-file).

> **Risk disclaimer:** Trading involves substantial risk of loss. MetaEq is provided for research and educational purposes under the MIT license, without warranty or financial advice. Always test on a demo account first.

---

## Using the MT5 version

`MetaEq.mq5` is the MQL5 port of the cTrader portfolio cBot. It implements the same strategy list (S1–S10), uses a magic-number bank per strategy and enforces the same global risk model. A ready-to-load preset ships at `Sets/MetaEq.mt5.set`.

1. Open `MetaEq.mq5` in MetaEditor and compile it.
2. Load `Sets/MetaEq.mt5.set` with the **Load** button in the EA inputs dialog, or set inputs manually.
3. Enable automated trading and attach the EA to a liquid chart (the cBot notes below about chart-driven ticks still apply).
4. Confirm the journal logs the expected magic numbers and that only the strategies you enabled are trading.

The cTrader cBot below remains the most extensively documented implementation. Where the cBot documentation mentions cTrader-specific concepts (cBot parameters, provision tokens, cTrader Cloud), the MT5 EA uses the equivalent MQL5 inputs and presets.

---

## Repository layout

```text
MetaEq/
├── MetaEq.sln                 Visual Studio solution for the cBot
├── MetaEq/MetaEq.cs           cTrader cBot (portfolio engine + strategies)
├── MetaEq/GlobalUsings.cs     cAlgo global usings
├── MetaEq.mq5                 MetaTrader 5 port of the portfolio engine
├── Sets/
│   ├── MetaEq__NAS100_h1.cbotset   Reference cBot parameter set
│   └── MetaEq.mt5.set              Reference MT5 preset
└── Results/                   Example cTrader backtest reports
```

## Contents

1. [Strategies at a glance](#1-strategies-at-a-glance)
2. [Requirements and installation](#2-requirements-and-installation)
3. [How the bot is organised](#3-how-the-bot-is-organised)
4. [Time and clock conventions](#4-time-and-clock-conventions)
5. [Strategy reference](#5-strategy-reference)
6. [Portfolio guard](#6-portfolio-guard)
7. [State persistence and restarts](#7-state-persistence-and-restarts)
8. [Warm-up and backtesting](#8-warm-up-and-backtesting)
9. [Labels, logs and monitoring](#9-labels-logs-and-monitoring)
10. [Setup checklist](#10-setup-checklist)
11. [Known limitations](#11-known-limitations)
12. [Troubleshooting](#12-troubleshooting)
13. [The reference set file](#13-the-reference-set-file)
14. [Deploying on cTrader Cloud, step by step](#14-deploying-on-ctrader-cloud-step-by-step)

---

## 1. Strategies at a glance

The table describes the **reference configuration** in `Sets/MetaEq__NAS100_h1.cbotset` (chart `NAS100`, `h1`). Strategies 1 to 9 are enabled and the portfolio guard is off. Strategy 10 (NAS100 Monday) was added after the set file was saved, so the set does not contain its parameters: it takes its code defaults and is **off** until `Enable NAS100 Monday Strategy` is switched on. The code defaults, where they differ, are listed in section 5.

| # | Strategy | Direction | Symbol(s) | Style | Risk per trade | Status |
|---|---|---|---|---|---|---|
| 1 | **CryptoEdge A** | Long | `USDJPY` | H4 breakout above a 3-bar high and the 200 EMA, trailing stop at the 5-bar low, one position at a time | 0.5% of balance | On |
| 2 | **CryptoEdge B** | Long | `XAUUSD` | Same logic with its own settings | 0.25% of balance | On |
| 3 | **IVB** (Intraday Volatility Breakout) | Both | Chart symbol | Daily ATR(7) levels at 0.25 ATR from the entry-time open, M15 candle-close confirmation, low-volatility regime filter | Fixed 75 (account currency) | On |
| 4 | **ORB** (Opening Range Breakout) | Both | Chart symbol | Stop orders around a 120-minute range (04:00 to 16:00 broker clock), 10-point buffer, 2.5R target, 20-day trend filter, 3-loss breaker | Fixed 50 (account currency), max 10 lots | On |
| 5 | **Trend Pullback A** | Long | `NAS100` | H1 pullback to the 20 EMA inside a daily 50/200 EMA uptrend, ATR trailing stop | 0.5% of balance | On |
| 6 | **Trend Pullback B** | Long | `USDJPY` | Same logic on H4 | 1.0% of balance | On |
| 7 | **Breakout A** | Long | `USDJPY` | Asian-session range (03 to 06 broker clock) buy stop, 75 EMA gate on H1, exit 17 | Fixed 0.1 lots | On |
| 8 | **Breakout B** | Both | `XAUUSD` | Gold session-range breakout (03:00 to 08:00 UTC), range must be at least 2.0 times the 50-session average, ATR profit trail, 3.25% profit cap | Fixed 0.05 lots, 1.25% stop | On |
| 9 | **Gotobi** | Both | `USDJPY` | Tokyo-fix calendar trade on "gotobi" days: long from 03:00 JST, short from 09:55 JST | Fixed 100 USD (USD account required) | On |
| 10 | **NAS100 Monday** | Long | `NAS100` | Buy at the Monday day-open, exit at the Tuesday close, no stop loss | Fixed 100 (account currency) or fixed lots, max 10 lots | Off (not in the set file) |

Each strategy has its own enable switch, its own parameters, and its own order label, so strategies never manage each other's positions.

The risk figures are independent per strategy and are **not** capped across the portfolio unless the portfolio guard is enabled (section 6).

---

## 2. Requirements and installation

- **Platform:** cTrader Desktop (Windows or Mac) with Automate, able to build a cBot from a `.cs` file. The code uses modern C# syntax (`readonly struct`, inline `out` variables, interpolated strings).
- **Account:** written for a Pepperstone-style account whose server clock is GMT+2 in winter and GMT+3 in summer (UTC broker clocks are also handled by the ORB clock check). Other brokers work when the clock parameters are set correctly (section 4).
- **Account currency:** **USD** is required for Gotobi in `FixedUsdRisk` mode (the reference set uses it). On any other account currency that engine logs the problem and stays idle.
- **Symbols:** every listed symbol must exist in the broker's Market Watch under the same name. A missing symbol disables that strategy with a log line. Index names differ between brokers (for example `NAS100` or `US100.cash`).
- **Data:** the cBot reads minute, hourly, 4-hour and daily bars, so the broker must provide enough history (section 8).

**Install**

1. In cTrader, open *Automate* and create a new cBot.
2. Replace its code with `MetaEq.cs` and build it. The build must compile with no errors, and the *State* parameter group must show **ORB Breaker Seed** and **Simulate Live Warm-up**.
3. Add an instance on a chart, load the reference set (section 13) or set the parameters (section 10), and start it. For a cloud deployment, follow section 14.

The bot declares `TimeZone = UTC` and `AccessRights = None`. It reads and writes no files, which is what allows it to run on the cloud.

---

## 3. How the bot is organised

```
MetaEq.cs
├── Orb.Core.OrbStrategy        Platform-free opening-range / trend-filter logic
└── cAlgo.Robots.PortfolioBot   The cBot
    ├── Portfolio guard         Shared position cap and daily loss limit
    ├── CryptoEdge A / B        Bar-driven (new-bar events)
    ├── IVB                     Tick-driven
    ├── ORB                     Tick-driven
    ├── Breakout A / B          Tick-driven
    ├── Trend Pullback A / B    Bar and tick events per symbol
    ├── Gotobi                  Tick-driven, own engine
    ├── NAS100 Monday           Tick-driven, day bars built from ticks
    └── State persistence       Save / restore for live restarts
```

**Lifecycle**

- `OnStart` starts every strategy, restores saved state (live runs only), then runs the ORB warm-up for whatever the saved state did not provide.
- `OnTick` runs IVB, ORB, Breakout A, Breakout B and Gotobi in that order, then saves state.
- `OnStop` saves state one last time. In a backtest it also prints the `ORB SEED EXPORT` line (section 8).

**Important:** `OnTick` fires for the **chart symbol only**. IVB and ORB trade the chart symbol. Breakout A and B read their own symbol's prices but are driven by the chart's ticks, so the bot should be attached to a liquid, frequently ticking chart.

---

## 4. Time and clock conventions

Each strategy uses the clock it was verified on. Mixing these up is the most common configuration mistake.

| Strategy | Clock used | Controlled by |
|---|---|---|
| IVB | Server time + shift | `Trading Hours Shift` (default 0, reference set +3) |
| ORB | UTC + a fixed broker offset | `Broker UTC Offset (Hours)` (default 3) |
| Breakout A | UTC, broker (GMT+2/+3 with EU DST) or CET/CEST | `Session Clock` (0, 1 or 2; default 1) |
| Breakout B | **UTC** | Fixed. The hours are UTC hours. |
| Gotobi | **JST** (UTC + 9) | Fixed |
| NAS100 Monday | UTC + a fixed offset | `Broker UTC offset (hours)` in the *NAS100 Monday* group (default 0, so days change at UTC midnight) |
| CryptoEdge, Pullback | Bar timestamps | Timeframe parameters |

Breakout B deliberately uses UTC, not broker time, because a broker clock that shifts with daylight saving would move the session window by an hour during the year.

ORB prints a `CLOCK` line at start that compares `Server.Time` with `Server.TimeInUtc` and shows the resulting session clock. That line is the quickest check that the offset is right.

---

## 5. Strategy reference

Defaults in the tables are the code defaults from the parameter attributes. A "Reference set" column or row shows the value in `Sets/MetaEq__NAS100_h1.cbotset` where it differs.

### 5.1 CryptoEdge A and B

**Idea:** a long-only trend breakout on closed candles.

**Entry** (evaluated once per new candle, on the last closed candle):
- The close is above the highest high of the previous `Breakout Bars` candles, **and**
- The close is above the `EMA Length` EMA.
- Entry is a market buy. Position size is risk-based: `Risk Per Trade (%)` of account balance against the distance to the stop.

**Stop:** the lowest low of the last `Stop Loss Bars` candles. After entry, the stop is **raised** (never lowered) each new candle to the latest such low. There is no take profit.

**Position limits:** with `Allow Multiple Positions` on, up to `Max Positions` per symbol; otherwise one.

| Parameter | A default | B default | A reference set | B reference set |
|---|---|---|---|---|
| Trade Symbols (`\|`-separated, `ALL` or `CURRENT`) | `BTCUSD\|XAUUSD\|USDJPY` | *(empty)* | `USDJPY` | `XAUUSD` |
| Timeframe | `Hour4` | `Hour4` | `Hour4` | `Hour4` |
| EMA Length | 200 | 200 | 200 | 200 |
| Breakout Bars | 3 | 3 | 3 | 3 |
| Stop Loss Bars | 5 | 5 | 5 | 5 |
| Risk Per Trade (%) | 1.0 | 1.0 | 0.5 | 0.25 |
| Allow Multiple Positions | true | true | false | false |
| Max Positions | 5 | 5 | 5 | 5 |
| Enable Profit Lock | false | false | off (parameter not in the file) | off (parameter not in the file) |
| Profit Lock Trigger (account currency) | 100 | 100 | 100 | 100 |
| Profit Lock Give-back (% of peak profit) | 50 | 50 | 50 | 50 |

Order labels: `Multi CryptoEdge A` and `Multi CryptoEdge B`. Open positions keep being managed even if the strategy is disabled.

**Profit lock (optional, per engine, off by default).** Each engine has three parameters in its own group: `Enable Profit Lock`, `Profit Lock Trigger (account currency)` and `Profit Lock Give-back (% of peak profit)`.

- A position is *armed* once its floating profit (net of commission and swap, in account currency) reaches the trigger amount.
- From then on the bot tracks the position's **peak profit**. The floor is `peak x (1 - give-back / 100)`.
- If the profit falls to or below the floor, the position is closed at market. With a trigger of 100 and a give-back of 50%, a position that reaches 100 is closed if it falls back to 50; if it climbs to 300 first, the floor rises to 150.
- The floor only ever rises. A give-back of 100% closes the position at break-even once armed.
- The check runs on a 1-second timer, so it covers every CryptoEdge symbol, not only the chart symbol. Peaks are sampled once a second, so the real exit price can differ from the floor, especially in fast markets.
- It works on open positions even if the strategy switch is off, and runs alongside the normal trailing stop. Whichever exits first applies.
- Peaks are saved with the rest of the state (section 7), so a restart does not weaken the protection.
- Log lines: `PROFIT LOCK armed`, `PROFIT LOCK exit`, and `profit lock ON | trigger … | give-back …` at start.

### 5.2 IVB (Intraday Volatility Breakout)

A port of an MQL5 expert (`IntradayVolatilityBreakout.mq5`). It trades the **chart symbol**.

**Daily levels (calculated once per day, at or after `Entry Window Start`):**
- Reference price: the open of the M1 bar at the entry time.
- Upper level: reference + `ATR Multiplier for Breakout Levels` × daily ATR(`ATR Period (Daily)`).
- Lower level: reference − the same amount.
- Stop distance: `ATR Multiplier for Stop Loss` × daily ATR.

**Regime filter:** compares a short daily ATR (`Short-Term ATR Period`, default 1) with a long one (`Long-Term ATR Period`, default 5) multiplied by `Regime Factor`.
- `LowVolatility` mode (default): trade only when short ATR is **below** the threshold.
- `HighVolatility` mode: trade only when it is **above**.

**Entry:** between `Entry Window Start` and `Latest Entry Time`.
- Normal mode: price touching the upper level opens a long; touching the lower opens a short (subject to `Allowed Trade Direction`).
- `Reverse Mode (Fade Breakout)`: the signals are swapped (upper → short, lower → long).
- `Require Candle Close Confirmation` (default true) uses the close of the `Confirmation Timeframe` candle (default `Minute15`) instead of an immediate touch.

**Exit:** stop loss only (no take profit), plus a forced close at `Close All Positions Time`. A position left over from a previous day is closed. An optional `Max Profit Per Trade` closes a trade once it reaches that profit in account currency.

**Sizing:** `Fixed Risk Amount (Account Currency)` against the stop distance.

**Behaviours inherited from the MQL5 original:**
- Any open position on the chart symbol blocks new IVB entries, including positions from other strategies.
- At most one trade per day (the "trade taken" flag).

| Parameter | Default | Reference set |
|---|---|---|
| ATR Period (Daily) | 5 | 7 |
| ATR Multiplier for Breakout Levels | 0.25 | 0.25 |
| ATR Multiplier for Stop Loss | 0.25 | 0.25 |
| Short / Long ATR Period | 1 / 5 | 1 / 5 |
| Regime Factor / Mode | 1.0 / `LowVolatility` | 1.0 / `LowVolatility` |
| Direction / Reverse | `Both` / false | `Both` / false |
| Confirmation | `Minute15` candle close | `Minute15` candle close |
| Fixed Risk Amount | 500 | 75 |
| Entry / Latest Entry / Close | 16:30 / 18:05 / 22:55 | 15:30 / 18:05 / 22:55 |
| Trading Hours Shift | 0 | 3 |
| Label Prefix | `IVB_` | `IVB_` |

### 5.3 ORB (Opening Range Breakout)

Trades the **chart symbol** and is a port of a Python tick back-tester (`orb_tick_bt.py`) that is meant to agree with this implementation. The pure logic lives in `Orb.Core.OrbStrategy`.

**Session and range:**
- Session on the broker clock: `Session Start` 04:00 to `Session End` 16:00 (defaults).
- The range is the high and low of the first `Range Minutes` (default 120) of the session, built from raw ticks.

**Orders (placed on the first tick at or after the end of the range):**
- Buy stop at range high + buffer; sell stop at range low − buffer.
- The buffer is `Breakout Buffer (Points)` (default 10) × the symbol's **tick size** (not pip size). This is deliberate: it matches the Python engine's units. Using the pip size would make the buffer ten times larger on 3-digit JPY pairs.
- Each stop loss sits at the **opposite edge** of the range, so the risk is the range plus the buffer.
- Optional take profit at `Take Profit (R Multiple)` times that risk (0 = off).
- Entry orders expire at session end, and anything still open is flattened at session end.
- The design is "first breakout wins": once one side triggers, the opposite order is meant to be cancelled.

**Trend filter:** with `Trend Filter Days` > 0 (default 20), the trailing return over that many completed trading days decides the side:
- Above +`Trend Threshold (% Change)` (default 1.0%): longs only.
- Below −threshold: shorts only.
- Inside the dead band: no trade that day.
- The filter uses **completed** days only (yesterday's close against the close N days earlier), to avoid look-ahead. The closes are rebuilt from minute history at start (section 8), so the filter is active from the first session. If that history is unavailable, the filter stays inert (both sides allowed) until `Trend Filter Days + 1` closes have been collected from live ticks.

**Consecutive-loss breaker:** after `Max Consecutive Losing Days` (default 3) losing days in a row (measured in R multiples), ORB sits out the next day. That day books 0R, which resets the streak. The streak at the start is rebuilt as described in section 8: a 40-day tick replay in backtests, and a pasted seed (or an approximate minute-bar replay) on live and cloud runs, which never request tick history.

**Incomplete-range protection:** if the first tick in the range window arrives 30 or more minutes late, the day is refused rather than trading a narrower range.

**Sizing:** `Fixed Risk Amount (Account Currency)`, capped by `Max Lots` (default 10).

**Platform workarounds in the code (commented in the source):** the bot scans stop-loss and take-profit hits tick by tick itself, because on the tested platform a take profit can be dropped when an order fills already beyond it.

| Parameter | Default | Reference set |
|---|---|---|
| Range Minutes | 120 | 120 |
| Session Start / End (broker clock) | 04:00 / 16:00 | 04:00 / 16:00 |
| Broker UTC Offset | 3 | 3 |
| Trade Longs / Shorts | true / true | true / true |
| Breakout Buffer (Points) | 10 | 10 |
| Take Profit (R) | 2.0 | 2.5 |
| Trend Filter Days / Threshold | 20 / 1.0% | 20 / 1.0% |
| Fixed Risk Amount / Max Lots | 100 / 10 | 50 / 10 |
| Max Consecutive Losing Days | 3 | 3 |
| Label Prefix | `ORB_` | `ORB_` |

### 5.4 Trend Pullback A and B

Long-only. Each engine has its own symbols, timeframe, indicators, risk and label. Positions are matched by label prefix, so A never touches B. **The two prefixes must be different.** If they match, engine B starts idle and logs `label prefix '…' is already in use by Trend Pullback A - engine idle`.

**Daily regime (last completed daily bar):** all three must hold:
- Daily fast EMA is above the daily slow EMA.
- Daily close is above the fast EMA.
- Daily close is above the previous daily close.

**Entry signal (last closed entry-timeframe bar):** all four must hold:
- Pulled back into the EMA: the low touched the entry EMA, or the bar before closed below it.
- Bullish candle (close above open).
- Close above the entry EMA.
- Close above the previous bar's high.

**Orders:** one trade at a time per symbol. Market buy with a stop at `ATR Stop Loss Multiplier` × ATR below the ask. Sized as `Risk Per Trade (%)` of balance.

**Trailing stop:** on every tick, the stop trails at `ATR Trailing Stop Multiplier` × ATR below the bid and only moves up. Trailing continues even if the strategy is disabled, so open positions stay protected.

| Parameter | A default | B default | A reference set | B reference set |
|---|---|---|---|---|
| Trade Symbols | `EURUSD\|GBPUSD\|USDJPY\|XAUUSD` | same | `NAS100` | `USDJPY` |
| Entry Timeframe | `Hour` | `Hour4` | `Hour` | `Hour4` |
| Entry EMA | 20 | 20 | 20 | 20 |
| Daily Fast / Slow EMA | 50 / 200 | 50 / 200 | 50 / 200 | 50 / 200 |
| ATR Period | 14 | 14 | 14 | 14 |
| ATR Stop / Trail Multiplier | 2.0 / 2.5 | 2.0 / 2.5 | 2.0 / 2.5 | 2.0 / 2.5 |
| Risk Per Trade (%) | 1.0 | 1.0 | 0.5 | 1.0 |
| Label Prefix | `TPA_` | `TPB_` | `TPA_` | `TPB_` |
| Enabled | Yes | No | Yes | Yes |

### 5.5 Breakout A (Asian session, long only)

**Range:** `Range Start Hour` (3) to `Range End Hour` (6) on the clock chosen by `Session Clock`, built from ticks of the strategy symbol (default `USDJPY`).

**Order:** a **buy stop** placed once the range closes:
- Entry level: range high minus `Range Trim (pips)` (default 1.2).
- Stop distance: range height in pips minus twice the trim.
- If the stop distance is zero or negative, the day is skipped.

**EMA gate:** with `Use EMA Trend Gate` (default on), the bid must be above the EMA (`EMA Period` 75 on `EMA Timeframe` `Hour`); otherwise the bot stands aside that day.

**Exit:** all positions are closed and resting orders cancelled at `Exit Hour` (17). Position size is fixed lots (`Lots`, default 0.1).

| Parameter | Default and reference set |
|---|---|
| Symbol | `USDJPY` |
| Range Start / End / Exit Hour | 3 / 6 / 17 |
| Range Trim (pips) | 1.2 |
| Lots | 0.1 |
| Session Clock | 1 (broker GMT+2/+3) |
| Use EMA Gate / Period / Timeframe | true / 75 / `Hour` |
| Label Prefix | `BOA_` |

### 5.6 Breakout B (gold, both sides)

Disabled by default in the code and **enabled** in the reference set. The code comments describe it as the gold session-range breakout verified in MT5.

**Range:** 03:00 to 08:00 **UTC** on `XAUUSD`, built from ticks.

**Orders (placed when the range closes):**
- Buy stop at range high minus `Range Trim (price)`; sell stop at range low plus the same trim.
- Stop loss at `Stop (% of entry price)` (1.25%) from the entry level.
- If price has already moved through the level when the orders are placed, the bot takes the trade at market instead.
- Exit: everything is flattened at `Exit Hour` / `Exit Minute` (16:00 UTC).
- Fixed lots: `Lots`.

**Entries per day:** with `One Entry Per Day` (default on), the first fill cancels the opposite order. Turned off, up to `Max Entries Per Day` (max 2, one per side) are allowed.

**Relative-range filter:** today's range (as a percentage of price) is compared with the mean of the last `Relative Range Lookback` sessions. If today's range is below `Relative Range Min` times that mean, the day is skipped. Ten sessions of history are needed before the filter can reject a day; the bot loads that history automatically at start (section 8).

**Other filters and protection:**
- `Max Spread (% of price)`: withdraws resting orders while the spread is too wide and re-arms them when it normalises (0 = off).
- `Ignore Portfolio Position Cap`: lets Breakout B ignore the combined position cap (the daily loss limit is always honoured).
- `Max Profit (% of price)`: closes a trade at that profit (0 = off).
- `Use ATR Profit Trail`: once the trade is up `Start Trailing After Profit`, the stop follows the best price at ATR × multiplier, with a floor at `Locked Profit Once Active` above entry.
- `History Start Date`: see section 8.

**Recorded results (from the source comments, MT5, 2018 to 2026, with the code defaults):** about +$7,820 at 0.03 lot (profit factor 1.30, max drawdown about $904) and +$5,213 at 0.02 lot (max drawdown about $603). These are historical notes from the original source comments, not a guarantee, and they were recorded with the code defaults, not the reference set.

| Parameter | Default | Reference set |
|---|---|---|
| Symbol | `XAUUSD` | `XAUUSD` |
| Range Start / End / Exit (UTC) | 03:00 / 08:00 / 16:00 | 03:00 / 08:00 / 16:00 |
| Range Trim (price) | 0.10 | 1.0 |
| Stop (%) | 1.25 | 1.25 |
| Lots | 0.02 | 0.05 |
| Relative Range Min / Lookback | 0.70 / 20 | 2.0 / 50 |
| Max Spread (%) | 0 (off) | 0 (off) |
| Max Profit (%) | 0 (off) | 3.25 |
| ATR trail | off | on: `Minute15`, period 49, multiplier 3.0, start 1.0%, lock 0.1% |
| One Entry Per Day / Max Entries | true / 2 | true / 2 |
| History Start Date | blank | 2026-10-01 |
| Label Prefix | `BOB_` | `BOB_` |
| Enabled | No | Yes |

### 5.7 Gotobi (Tokyo fix)

A port of `FERG_GOTOBI_TOKYO_FIX_v1_02`. On days when Japanese companies settle payments, there is a recurring USD/JPY flow into the Tokyo fix.

**Calendar:** event dates are the 5th, 10th, 15th, 20th, 25th and month-end, **rolled back to the previous Japanese business day**. `Calendar` selects the set (`FiveToThirty`, `FiveToTwentyFivePlusEom` (default), `ThirtyPlusEom`). `Control` selects which days to trade (`EventDays` (default), `NonEventDays`, `AllBankDays`). JST Mondays are skipped by default.

**Trades (times in JST):**
- Long leg: entry 03:00, exit at the fix, 09:55.
- Short leg: entry 09:55, exit 10:20.
- `Legs` selects `LongOnly`, `ShortOnly` or `LongAndShort` (default).
- `Entry grace minutes` (default 2) is how late an entry may still be taken.
- `Require rise for short` (default false) can require the price to have risen first.
- `Require JPY symbol` (default true) refuses non-JPY symbols.

**Risk:** stop at ATR(H1, `ATR period` 14) × `ATR multiplier` (2.5). `Risk mode`: `FixedUsdRisk` (default, `Fixed risk USD` = 100, **USD accounts only**), `PercentRisk` (0.5%), or `FixedLots` (0.01).

**Spread cap:** 3 pips for FX pairs, 3 basis points for non-FX symbols.

The symbol defaults to the chart symbol; the reference set pins it to `USDJPY`. Labels: `GTO_` prefix. All other Gotobi values in the reference set equal the code defaults.

### 5.8 NAS100 Monday

A calendar strategy, ported from a standalone cBot (`ORBPortfolio.cs`, a name that has nothing to do with the ORB strategy above) and merged into this bot. **Off by default**: it needs `Enable NAS100 Monday Strategy` (in the *Portfolio Guard* group) and its own parameters in the *NAS100 Monday* group.

**Rule:** buy at the Monday day-open, close at the Tuesday close. A day is `(UTC + Broker UTC offset).Date`, and daily values are built from the tick stream, so they match the Python minute-store aggregation the idea was researched on. The Tuesday exit fires on the first tick of Wednesday. There is **no stop loss**.

**Sizing:**
- `Fixed lots` above 0: that many lots, rounded down to the broker's volume step.
- Otherwise `Fixed risk (account currency)` is converted to units using the average of the last 5 completed daily ranges, floored at 0.5% of price (so the "risk" is that distance, not a real stop).
- `Max lots` caps both methods.

**Symbol:** the `Symbol` parameter (default `NAS100`) must exist in Market Watch. If it is not the chart symbol, the strategy subscribes to that symbol's ticks itself. If the symbol is missing, the strategy disables itself and logs `MONDAY | DISABLED`. A broker that calls the index something else (for example `US100.cash`) needs this parameter changed.

**Differences from the standalone cBot:**
- It obeys the portfolio guard (a blocked Monday logs `MONDAY | GUARD` and does not enter) and counts in the combined position cap.
- A duplicate guard checks for an existing position, pending order or closed trade from the same day before buying (`MONDAY | DUPLICATE GUARD`).
- Its day state is saved with the rest of the state (section 7), so restarting on a Monday does not buy a second time. The standalone cBot would.
- The switch gates **entries** only. A Monday position that is open when the switch is turned off (or the bot is restarted with it off) is still closed on Tuesday.
- The profit lock is the shared one (section 5.9, group *Profit Lock NAS100 Monday*).
- Order label: `MON <symbol>`, for example `MON NAS100`.

| Parameter | Default |
|---|---|
| Enable NAS100 Monday Strategy | false |
| Symbol | `NAS100` |
| Broker UTC offset (hours) | 0 |
| Fixed risk (account currency) | 100 |
| Fixed lots (0 = use fixed risk) | 0 |
| Max lots | 10 |
| Trade longs | true |

**Things to know:**
- A bot started in the middle of a Monday with no saved state buys at that moment's price, not at the day open, because the first tick it sees is treated as the open. The duplicate guard prevents a second buy, but it cannot make the first one an open-price entry. Starting the bot before the Monday open (or on any other day) avoids this.
- On the chart symbol, an open Monday position blocks **IVB** entries on that symbol (IVB blocks on any position on its symbol, section 5.2), so IVB does not trade on Mondays and Tuesdays while Monday holds. ORB and the Pullback engines are not affected.
- Log prefix: `MONDAY |`, and `MONDAY STATE |` after a restore.

### 5.9 Profit lock (every strategy)

Every strategy has an optional **profit lock**, **off by default**. CryptoEdge A and B have their own three parameters in their groups (section 5.1); every other strategy has a group named `Profit Lock <strategy>` (`IVB`, `ORB`, `Trend Pullback A`, `Trend Pullback B`, `Breakout A`, `Breakout B`, `Gotobi`, `NAS100 Monday`) with the same three parameters:

| Parameter | Meaning | Default |
|---|---|---|
| Enable Profit Lock | Switch for that strategy only | false |
| Profit Lock Trigger (account currency) | Floating profit (net of commission and swap) that arms the lock | IVB 75, ORB 50, others 100 (NAS100 Monday 100) |
| Profit Lock Give-back (% of peak profit) | How much of the peak profit may be given back before the position is closed | 50 |

**Rule.** A position is armed once its profit reaches the trigger. From then on the bot tracks its peak profit, and the floor is `peak x (1 - give-back / 100)`. If the profit falls to or below the floor, the position is closed at market. The floor only rises. With a trigger of 100 and a give-back of 50%, a position that reaches 100 closes at 50; if it first reaches 300, it closes at 150. A give-back of 100% closes at break-even once armed.

**Behaviour.**
- It only protects profit that already exists. It never limits a losing trade, so it does not help a strategy that loses before it ever reaches the trigger.
- One 1-second timer serves all strategies, so positions on any symbol are covered, not only the chart symbol. Peaks are sampled once a second, so the actual exit price can differ from the floor in fast markets.
- Positions are matched by each strategy's own label prefix, so strategies never lock each other's trades.
- It runs alongside each strategy's own exits (stops, targets, trails, session-end and time exits). Whichever exits first applies, and the strategy's own bookkeeping sees an ordinary closed position.
- Peaks are saved with the rest of the state (section 7), so a restart does not weaken the protection.
- **ORB:** the breaker's R multiples are booked from the actual net profit of each closed trade, so a lock exit is booked like any other exit. With the ORB lock enabled the results no longer match the Python reference, because trades exit earlier than the reference walk would.
- Log lines: `<strategy>: profit lock ON | trigger … | give-back …` at start, then `PROFIT LOCK armed` and `PROFIT LOCK exit` per position.

---

## 6. Portfolio guard

An optional, shared safety layer. **Off by default** (`Enable Portfolio Guard` = false), and off in the reference set.

| Parameter | Default | Meaning |
|---|---|---|
| Max Combined Open Positions | 3 | No new entries while this many bot positions (all strategies combined) are open. 0 = off. (The reference set uses 0.) |
| Max Portfolio Daily Loss USD | 0 | Once realized loss for the day reaches this, new entries are blocked. 0 = off. |
| Flatten All On Guard Trip | false | Also closes every bot position and cancels ORB and Breakout B pending orders when the daily loss limit trips. |

The per-strategy enable switches (`Enable CryptoEdge A Strategy`, `Enable ORB Strategy`, and so on) are in the same *Portfolio Guard* parameter group.

**Who obeys it:** CryptoEdge, IVB, ORB, Trend Pullback, Breakout B, Gotobi and NAS100 Monday check the guard before entering. **Breakout A does not check it** (see section 11).

The "daily realized" figure counts closed positions carrying one of the bot's own labels, and resets at the start of each server day.

---

## 7. State persistence and restarts

**Problem:** a cBot keeps its working state in memory. Without saving, a restart in the middle of a session would, for example, close an open ORB or Breakout trade as a "carried" position, lose the day's range, forget that the day's trade was already taken, and reset the loss breaker, trend filter and daily loss limit.

**Solution:** in **live** runs, the bot saves its state to the instance's local storage about once a second (only when something changed, plus a heartbeat every 15 seconds and a final save on a clean stop), and restores it at the start of `OnStart`, before the ORB warm-up runs.

**What is saved**

| Component | Saved state |
|---|---|
| Portfolio guard | Day, realized loss, flatten flag |
| IVB | Tracking date, "trade taken today" |
| CryptoEdge | Last candle evaluated per symbol, profit-lock peak per armed position |
| Profit lock (all other strategies) | Peak profit per armed position |
| ORB | Trend-filter closes, loss-breaker history, today's range, armed flag, planned risk, stop and target levels, today's R |
| Breakout A | Day, range, locked, placed, finished |
| Breakout B | Day, range, locked, placed, entries, spread flag, relative-range history |
| NAS100 Monday | Current day, "holding a Monday position" flag, Monday open, and the last 5 daily ranges. The intraday high / low / close are not saved, so after a restart that day's range is not booked into the average. |
| Pullback, Gotobi | Nothing needed. They rebuild from positions, history and bars. |

**Restore behaviour**

- State is restored as saved, including the day it belongs to. Each strategy's normal day-rollover then runs as it would have without the restart, so open positions and resting orders are no longer closed or cancelled simply because the bot restarted.
- If the bot was down for **more than 2 minutes while a session range was being built**, the range is incomplete. ORB, Breakout A and Breakout B then skip that day and log a `RESTART` line, instead of trading a partial range.
- A snapshot older than **10 days** is ignored.
- Backtests and optimisations **never** read or write saved state.

**Parameters (group "State")**

| Parameter | Default | Purpose |
|---|---|---|
| Persist State Across Restarts (live only) | true | Master switch. |
| Discard Saved State On This Start | false | Wipes the saved snapshot and starts fresh. Must be switched off again afterwards, or every restart wipes the state. |
| ORB Breaker Seed (from backtest export) | *(empty)* | Day results for ORB's loss breaker, pasted from a backtest's `ORB SEED EXPORT` log line. Used only on a live/cloud start that has no saved state (section 8). |
| Simulate Live Warm-up (backtest only, for testing) | false | Makes a backtest take the live warm-up path (no tick history, seed applied) so that path can be tested before going live. |

**Log lines to look for at start:** `STATE | no saved state - starting fresh` on a first start, and `STATE | restoring snapshot saved …` followed by `ORB STATE`, `BOA STATE`, `BOB STATE` after a restart. A `… RESTART … NO ORDERS today` line means a range was missed.

**Storage key rule.** cTrader local-storage keys may contain only Latin letters, numbers and spaces. The bot uses the key `MetaEqStateV1`. Earlier versions used a key containing dots, which cTrader rejected on live and cloud runs (log: `STATE | read failed: The keys can only contain Latin letters, numbers and spaces...`), so nothing was ever saved or restored and every restart repeated the full warm-up. Backtests never touch storage, so the problem only appeared live. Any renamed key must keep to letters, numbers and spaces.

**Duplicate-order guard.** Before ORB, Breakout A or Breakout B places an entry order, the bot checks whether that side already exists today as a pending order, an open position or a closed trade with the same label, symbol and direction. If it does, the order is not placed again and the log shows `… DUPLICATE GUARD …`. This covers a crash in the second before a save, or any other case where the restored state is slightly out of date.

**Residual risks:** days the bot was down are not recovered, and the ORB trend filter will have a gap for each missed day. The duplicate-order guard covers the pending-order strategies (ORB, Breakout A, Breakout B). The strategies that enter at market (CryptoEdge, IVB, Pullback, Gotobi) rely on their own one-position or one-trade-per-day checks.

---

## 8. Warm-up and backtesting

### Every strategy starts warmed up

Several strategies need a run-in before their numbers are reliable (EMAs, ATR, ORB's trend closes, Breakout B's range history). If a backtest only had the bars the platform loads by default, results would depend on **where the backtest starts**: a Jan–Mar run would differ from separate Jan, Feb and Mar runs.

To remove that, each strategy asks the platform for the history it needs **before it builds its indicators**, using `Bars.LoadMoreHistory()`. This is automatic, needs no parameter, and runs in both backtests and live starts.

| Strategy | History requested at start |
|---|---|
| CryptoEdge A/B | 5 × `EMA Length` bars on the strategy timeframe (1,000 H4 bars by default) |
| Trend Pullback A/B | 5 × the longer of the entry-EMA and ATR periods on the entry timeframe; 5 × the daily slow EMA in daily bars (1,000 by default) |
| Breakout A | 5 × `EMA Period` bars on the EMA timeframe (375 H1 bars by default) |
| IVB | 10 × the longest ATR period + 5 daily bars |
| Gotobi | 10 × `ATR period` H1 bars |
| ORB | Minute history for the trend closes (about 100 calendar days with the breaker replay). The trend filter's daily closes are rebuilt from it in backtests and live alike. The loss breaker is rebuilt by replaying the last 40 broker days on **tick data in backtests**. Live and cloud runs **never request tick history** (it can run the instance out of memory): the breaker comes from the ORB Breaker Seed, or from a minute-bar replay if there is no usable seed (see below). |
| Breakout B | Minute history for the lookback sessions (about 38 calendar days for 20 sessions); the range history is then rebuilt from it. The optional `History Start Date` can reach further back and wins if it does. Its ATR trail bars (if the trail is on) also get 10 × the ATR period. |

**What to check in the log.** Each request prints a `WARMUP` line with the number of bars, the oldest bar and how many were needed. A line starting `WARMUP | WARNING` means the platform could not supply that much history, and the early part of the run can differ from a longer run. In that case the backtest should start earlier, or the broker must provide more data for that symbol and timeframe. ORB prints `ORB WARMUP | seeded N daily closes …` and says whether the trend filter is active from the first session.

### ORB's loss breaker

The breaker depends on earlier **trades**, not just earlier prices, so the bot replays the last 40 completed broker days with ORB's own rules and books each day's result into the breaker's history. In backtests the replay uses **tick data**, the same way the live bot works:
- The range is built from the bids inside the range window.
- Orders are placed at the first tick after the window. A day is refused if the first window tick came 30 or more minutes late.
- Long orders fill on the ask and short orders on the bid. Stops and targets are checked on every tick, stop first.
- The trend side, the breaker itself and the session-end exit are applied as in live trading.
- Only the sign of each day's result matters to the breaker, so the streak at the start comes out right as long as the replay covers a few days after the last winning or flat day. Forty days covers that comfortably, at the cost of a larger tick download at start.

The log shows what happened: `ORB WARMUP | breaker replayed over N days (… winning, … losing, … flat) | source: X tick-data days, Y minute-bar days | streak at start A of B`.

**Tick data fallback.** If the platform cannot supply ticks back to a given day, that day is replayed on minute bars instead (bid prices, current spread). A line `WARMUP | ORB ticks …` shows how far back the ticks reach. A `no tick data reached back far enough` line means the whole replay used minute bars and is approximate. Costs (commission, swap) are ignored in both cases.

### Live and cloud runs: no tick history

The trend closes are rebuilt from minute bars everywhere. The loss breaker's day results are the only part of the warm-up that needs tick data, and live runs skip it. On a live attach (a fresh account, a new instance, or a restart with no usable saved state) the breaker is filled from the first of these that applies:

1. **Saved state** from an earlier live run (section 7). It wins and the warm-up does nothing, because the real trades are a better source than a replay.
2. **The ORB Breaker Seed**, if it is valid: format `yyyy-MM-dd|R,R,R,...`, not dated after today, and at most 30 days old.
3. **A minute-bar replay** of the last 40 broker days. This is approximate. Tick history is never requested.

**Why live skips ticks.** On cTrader Cloud, requesting weeks of tick history for an index ran the instance out of memory inside the platform's own tick loader. That `OutOfMemoryException` is thrown on the platform's thread, so a `try/catch` in the bot cannot stop it, and the instance crashed (`process was unexpectedly terminated`). Backtests are unaffected because their tick data is local.

### Generating and using the ORB seed

1. Run a backtest on the chart symbol with the live ORB settings and tick data. Start it about 60 days before the go-live date and end it on the go-live date, so the last completed day is included.
2. At the end of the run the log prints `ORB SEED EXPORT | [2026-10-25|0,-1.02,0,2.0,...]`. The text between the brackets is the seed.
3. Paste it into **ORB Breaker Seed (from backtest export)** (group *State*) on the live or cloud instance. It is a parameter, so no rebuild is needed to refresh it.
4. Leave **Simulate Live Warm-up** off live (a live run detects itself) and start the instance. The log should show `ORB SEED | applied N day results through …`, `ORB WARMUP | seeded N daily closes …`, and no `OutOfMemoryException`.

The seed must come from the same symbol and ORB parameters as the live instance, so it is regenerated after any change to them. Days between the backtest end and the live start are not in the seed; the log adds `WARNING: days since the seed are missing` when the seed is more than 4 days old, and a seed older than 30 days is ignored. Once persistence works (section 7), the bot restores its own state on later restarts and the seed is not used.

### Testing the live path in a backtest

Pick a test date X (for example two months ago) and run three backtests on the same symbol and settings:

| Run | Backtest range | Settings | What to check in the log |
|---|---|---|---|
| 1. Make the seed | X minus 60 days to X | Normal | Copy the `ORB SEED EXPORT` text |
| 2. Reference | X to X plus 4 weeks | `Simulate Live Warm-up` off, seed empty | Note `streak at start` and the ORB trades (full tick replay) |
| 3. Live path | X to X plus 4 weeks | `Simulate Live Warm-up` on, seed pasted | Expect `ORB SEED | applied …` and `tick history skipped`, and no tick-loading lines |

Run 3 should show the same losing streak as Run 2's `streak at start`, and the same ORB trades, or differences only on days where the breaker state differs. Run 1 carries its breaker chain from earlier days while Run 2 rebuilds it from a 40-day replay, so the oldest values can differ slightly. One more run with the seed blank and `Simulate Live Warm-up` on should log `replaying on minute bars` and finish without errors, which is exactly what a cloud start does with a stale or missing seed.

### Breakout B and `History Start Date`

Breakout B's relative-range filter needs the previous sessions' ranges. It warms up automatically (table above). **`History Start Date (yyyy-MM-dd)`** in the *Breakout B Filter* group is only needed to look back further than the automatic amount.

- The log line `BOB | history load: oldest minute bar …` shows what was loaded. `BOB | WARNING: the platform has no minute data back to …` means the platform could not go that far back and the filter warms up from the oldest bar it got.
- With the default 20-session lookback only the last 20 sessions are used, so going further back than needed changes nothing. A longer lookback (the reference set uses 50) needs correspondingly more history.

### General notes

- ORB and Breakout A/B build their ranges from ticks. Backtests should use tick data to match the live behaviour.
- The ORB logic was verified against a Python engine on a specific tick store. The code comments list several data-gap cases (tick holes, gap fills) where platform behaviour differs from the Python walk, and the bot contains specific guards for them.
- Persistence (section 7) is disabled in backtests, so each backtest starts from a clean state.
- The warm-up loads more history than a bare start, so a backtest or a live attach may take a little longer to begin. In backtests the ORB tick replay over 40 days is the heaviest part; live runs skip it.

---

## 9. Labels, logs and monitoring

**Order labels** identify each strategy's positions. Each must be unique per bot instance, and the bot uses them to find its own positions.

| Strategy | Label / prefix |
|---|---|
| CryptoEdge A / B | `Multi CryptoEdge A` / `Multi CryptoEdge B` |
| IVB | `IVB_` |
| ORB | `ORB_` |
| Trend Pullback A / B | `TPA_` / `TPB_` |
| Breakout A | `BOA_` |
| Breakout B | `BOB_` |
| Gotobi | `GTO_` |
| NAS100 Monday | `MON <symbol>` (for example `MON NAS100`) |

**Log prefixes** to search for in the cBot log:

| Prefix | Meaning |
|---|---|
| `ORB DAY`, `ORB ARM`, `ORB RANGE`, `ORB CLOSED`, `ORB BREAKER`, `ORB GUARD` | ORB daily cycle, orders, results, breaker and guard decisions |
| `BOA ARM / SKIP / GATE / EXIT` | Breakout A decisions |
| `BOB ARM / SKIP / FILL / EXIT / SPREAD` | Breakout B decisions |
| `BOB \| relative-range history …` | The history the filter averaged over |
| `GOTOBI …` | Gotobi events, entries, skips, risk checks |
| `MONDAY \|`, `MONDAY STATE \|` | NAS100 Monday start-up, entries, exits, guard and duplicate-guard decisions, and state restore |
| `PORTFOLIO GUARD`, `PORTFOLIO FLATTEN` | Guard trips and flattening |
| `ORB / BOA / BOB DUPLICATE GUARD` | An entry order was not placed because that side already exists today |
| `ORB WARMUP`, `ORB SEED`, `ORB SEED EXPORT` | ORB warm-up source, seed applied or ignored, and the backtest export to paste into the seed parameter |
| `STATE \|` | Save and restore messages |

---

## 10. Setup checklist

1. **Strategies:** decide which to run and switch the rest off with the enable switches in the *Portfolio Guard* group.
2. **Chart:** attach to the symbol that IVB, ORB and Gotobi should trade (when Gotobi is not pinned to a symbol), and make sure it ticks regularly.
3. **Clocks:** confirm `Broker UTC Offset` (ORB), `Session Clock` (Breakout A) and `Trading Hours Shift` (IVB) match the broker. The ORB `CLOCK` line at start shows the result.
4. **Symbols:** confirm every listed symbol is available at the broker under the same name, including the pullback and CryptoEdge symbol lists.
5. **Label prefixes:** keep every prefix unique, in particular `TPA_` for Trend Pullback A and `TPB_` for Trend Pullback B. Instances running side by side need their own prefixes too.
6. **Account currency:** Gotobi's fixed USD risk needs a USD account.
7. **Risk:** review every fixed-risk and lot setting. They are independent per strategy, so the total risk is their sum.
8. **Portfolio guard:** consider enabling it with a daily loss limit.
9. **Backtest properly:** use tick data, and set `History Start Date` for Breakout B if a longer look-back is wanted (section 8).
10. **Live or cloud:** generate an `ORB SEED EXPORT` from a backtest ending on the go-live date, paste it into `ORB Breaker Seed`, and test the path first with `Simulate Live Warm-up` (section 8).
11. **NAS100 Monday (if used):** set `Symbol` to the broker's index name, check the day offset, and start the bot before a Monday open (section 5.8). Remember there is no stop loss.
12. **First live run:** watch the `STATE` and strategy log lines through a full session and one restart before leaving the bot unattended.

---

## 11. Known limitations

- **NAS100 Monday has no stop loss.** A Monday buy rides any drop until the Tuesday close. The profit lock only protects profit that already exists; it never limits a loss.
- **Breakout A ignores the portfolio guard.** It does not check the position cap or daily loss limit before placing its order.
- **Only chart-symbol ticks drive the tick-based strategies.** If the chart symbol stops ticking, IVB, ORB, Breakout A, Breakout B and Gotobi do not run.
- **IVB blocks on any position on the chart symbol,** including other strategies' positions (this matches the MQL5 original).
- **Combined risk is not capped by default.** Strategies size independently. The portfolio guard provides a shared limit.
- **A restart during a range window skips that day** for ORB, Breakout A and Breakout B (by design, see section 7).
- **Broker-specific assumptions:** ORB's session and tick-size handling were calibrated on reference data (NAS100 and GBPJPY). Other symbols need their own calibration.
- **The ORB breaker seed is only as good as the backtest it came from.** Days between the backtest end and go-live are missing, it must match the symbol and ORB settings, and without a valid seed the breaker comes from an approximate minute-bar replay. Live runs never use tick data for the warm-up.
- **Live restarts only:** persistence is not active in backtests, so restart behaviour can only be tested live or on a demo account.

---

## 12. Troubleshooting

| Symptom | Likely cause and what to check |
|---|---|
| A strategy never trades | Its enable switch is off, or its symbol is missing from Market Watch (look for `symbol '…' is not in the market watch`). |
| Cloud instance crashes at start with `OutOfMemoryException` or `process was unexpectedly terminated` | Tick history was requested for the ORB warm-up. A build that includes the live warm-up changes skips ticks on live runs; the log shows `live-style run - tick history skipped`. |
| `STATE \| read failed: The keys can only contain Latin letters, numbers and spaces` | An old storage key containing dots. The current key is `MetaEqStateV1`. Until fixed, state is never saved or restored on live runs. |
| `Trend Pullback B: label prefix 'TPB_' is already in use by Trend Pullback A - engine idle` | Both pullback engines have the same label prefix. `Label Prefix [TPA]` should be `TPA_` and `Label Prefix [TPB]` should be `TPB_`. |
| `fixed USD risk requires a USD account` | Gotobi is in `FixedUsdRisk` mode on a non-USD account. Use `PercentRisk` or `FixedLots`, or a USD account. |
| `ORB SEED \| … ignored` | The seed has a bad format, no values, is older than 30 days, or is dated after today. Regenerate it from a fresh backtest (section 8). |
| ORB breaker streak looks wrong after a live start | The `ORB SEED` and `ORB WARMUP` lines show which source was used. A minute-bar replay is approximate, and a seed does not include days after its date. |
| Results differ between split and continuous backtests | `WARMUP \| WARNING` lines (not enough history for some series). The ORB breaker replay ignores costs, and falls back to minute bars when tick data is not available far enough back, so small differences can remain. The `ORB WARMUP` lines show the source used. |
| `WARMUP \| WARNING …` or `BOB \| WARNING: the platform has no minute data back to …` | The platform could not load that much history. The backtest should start earlier, or the broker's data for that symbol and timeframe should be checked. |
| `BOB \| WARNING: the broker clock is not on the European DST rule` | Breakout B's seeded history may be one hour out. The server's time zone rules need checking. |
| ORB places no orders | Breaker active, trend dead band, guard blocking, or an incomplete range. Look for `ORB BREAKER`, `ORB TREND`, `ORB GUARD`, `ORB RANGE INCOMPLETE`. |
| `… DUPLICATE GUARD …` | The bot found that side's order, position or closed trade from today and did not place it again. Expected after a restart. |
| `… RESTART … NO ORDERS today` | The bot was down while that range formed. Expected behaviour. |
| State does not seem to restore | `Persist State Across Restarts` must be on, the run must be live, `Discard Saved State On This Start` must be off, and `STATE \|` lines should appear at startup. |
| IVB does not enter | A position (any strategy) is open on the chart symbol, the regime filter failed, or the time is outside the entry window. |
| `MONDAY \| DISABLED \| symbol '…' is not in the market watch` | The `Symbol` parameter of NAS100 Monday does not match the broker's name for the index. |
| NAS100 Monday never buys | `Enable NAS100 Monday Strategy` is off (the default), `Trade longs` is off, the portfolio guard blocked it (`MONDAY \| GUARD`), a duplicate was found (`MONDAY \| DUPLICATE GUARD`), or the bot was not running at the Monday day-open and the day boundary (offset) is not what was expected. |
| ORB buffer looks ten times too big or small | The buffer is points times tick size, not pips. See `Breakout Buffer (Points)`. |
| Pullback logs `symbol not found` | `Trade Symbols` for that engine does not match the broker's symbol name (for example `NAS100` against `US100.cash`). |

---

## 13. The reference set file

`Sets/MetaEq__NAS100_h1.cbotset` is a cTrader parameter file saved from an instance on **NAS100, h1**. It is plain JSON. It is loaded with the **Open** icon in the *Add instance* or *Modify parameters* window, and it only changes parameter values.

**Loading behaviour (per the cTrader documentation):**
- Parameters can only be changed while the instance is stopped.
- Opening a file also refreshes the chart symbol and timeframe. cTrader shows a warning if they differ from the chart the instance is attached to; if the warning is accepted, the values are applied and the instance stays on its original chart.
- A file made for a different cBot produces an error that lists the parameters the cBot lacks.
- A **Save** icon in the *Modify parameters* window exports the current values as a new set file.

**What the set configures:** strategies 1 to 9 enabled (NAS100 Monday, strategy 10, is not in the file and stays off), portfolio guard off (`MaxCombinedPositions` 0, daily loss limit 0), persistence on, discard-saved-state off. The per-strategy values are in the "Strategies at a glance" table (section 1) and the reference-set columns of section 5.

**Points to check before using the set on a given account:**

1. **Label prefixes must differ.** Trend Pullback A must use `TPA_` and Trend Pullback B `TPB_` (section 5.4).
2. **Symbol names must match the broker.** The set is saved on `NAS100`, and `PullbackSymbols` is `NAS100`. A broker with a different index name (for example `US100.cash`) needs the chart symbol and `PullbackSymbols` changed to match. ORB and IVB trade the chart symbol, so the chart must be the intended index.
3. **The set predates the seed, profit lock and Monday parameters.** It contains no `OrbBreakerSeed`, `SimulateLiveWarmup`, profit lock or NAS100 Monday parameters, so these take their defaults (seed empty, warm-up simulation off, profit locks off, Monday off). The seed is pasted after loading the set (section 8).
4. **The seed must match the set.** It is generated from a backtest that uses the same ORB values (take profit 2.5R, risk 50, buffer 10, trend 20 / 1.0%, breaker 3) on the same symbol.
5. **USD account:** Gotobi runs in fixed USD risk mode.
6. **Risk adds up.** The strategies size independently and the guard is off. Per trade the set risks: IVB 75, ORB 50 and Gotobi 100 (fixed amounts); CryptoEdge A 0.5% and B 0.25%, Pullback A 0.5% and B 1.0% (of balance); Breakout A 0.1 lots and Breakout B 0.05 lots (fixed size, so the money at risk depends on the stop). Several positions can be open at once.
7. **Breakout B is strict.** A relative range minimum of 2.0 over 50 sessions means a day trades only when its window range is at least twice the 50-session average, so trades are infrequent.
8. **Breakout B's `History Start Date`** is a fixed calendar date (2026-10-01) in the set. It only matters when it reaches back further than the automatic warm-up.

---

## 14. Deploying on cTrader Cloud, step by step

A cloud instance runs on cTrader's servers, so it keeps running with the local computer switched off. According to cTrader's documentation, live accounts can run up to 10 cloud instances 24/7, while demo accounts get 1 concurrent instance with a 7-day runtime cap, after which it stops and can be restarted. Limits can vary by broker, and the exact menu labels vary slightly between cTrader versions.

### Before starting

- A **USD** account (needed by Gotobi's fixed USD risk).
- Every symbol in the set is in the broker's Market Watch (`USDJPY`, `XAUUSD`, and the index).
- Cloud synchronisation is on in cTrader for Windows or Mac. It is always on in the web and mobile apps.
- cTrader Desktop (Windows or Mac) is available for a **tick-data backtest**, because the ORB seed comes from one.

### Part A: prepare the bot and the set

1. **Build** the current `MetaEq.cs` in cTrader Desktop (*Automate*, then build) and confirm it compiles with no errors. The *State* group must show **ORB Breaker Seed** and **Simulate Live Warm-up**.
2. **Load the set** into a backtest or local instance with the **Open** icon, then check the points in section 13: prefixes `TPA_` and `TPB_`, and symbol names that match the broker.
3. **Save the corrected set** with the **Save** icon in the *Modify parameters* window, so that exactly the tested configuration is deployed.

### Part B: test, then make the seed

4. **Backtest the corrected set** on the index chart with tick data, starting about 60 days before the deploy date and ending on the deploy date. The log should contain no `WARMUP | WARNING` lines that are not understood and accepted.
5. **Copy the seed.** At the end of the run, the text between the brackets of the `ORB SEED EXPORT | [ … ]` line is the seed.
6. **Test the live path** with the three runs in section 8 (*Testing the live path in a backtest*). This is done once, not for every deployment.

### Part C: deploy on the cloud

7. **Open the cBot** in cTrader (Windows or Mac) and click **Add instance**. Those apps offer both cloud and local instances, so a **cloud** instance is chosen. The web and mobile apps only offer cloud instances.
8. **Pick the chart:** the index symbol on **h1**, matching the set. ORB and IVB trade this symbol.
9. **Load the set** with the **Open** icon and select the corrected `.cbotset`. A symbol or timeframe warning should only be accepted when intentional.
10. **Check these parameters** before running:
    - `ORB Breaker Seed (from backtest export)`: the text copied in step 5.
    - `Simulate Live Warm-up`: **off**.
    - `Persist State Across Restarts`: **on**.
    - `Discard Saved State On This Start`: **off** (on for a single start only, for a deliberately clean slate).
    - `Label Prefix (unique per instance) [TPA]` is `TPA_` and `[TPB]` is `TPB_`.
11. **Pick the start time.** A start or restart while a range is forming makes ORB, Breakout A and Breakout B skip that day. All times are UTC and approximate, and should be checked against the broker clocks: ORB range about 01:00 to 03:00, Breakout A about 00:00 to 04:00 depending on the season, Breakout B 03:00 to 08:00. Starting outside roughly **00:00 to 08:00 UTC** avoids all three. Gotobi's long leg enters at about 18:00 UTC on event days, and IVB trades within its own entry window, so those times are best avoided too.
12. **Click Run.** The instance starts on the cloud and keeps running until it is stopped or an error occurs. The app does not need to stay open.

### Part D: verify the first start

13. **Open the instance log** and look for these lines, in roughly this order:
    - `ORB | CLOCK | … differ by 0h …` (server clock equals UTC, as the ORB offset expects).
    - `WARMUP | …` lines for every series, with **no** `WARNING`.
    - `ORB WARMUP | seeded N daily closes …` and `ORB SEED | applied N day results through …`.
    - `STATE | no saved state - starting fresh` on the very first start (no storage-key error).
    - `Trend Pullback A started (… prefix TPA_)` and `Trend Pullback B started (… prefix TPB_)`.
    - `PortfolioBot started: …`.
14. **Check that none of these appear:** `OutOfMemoryException`, `crashed with error`, `process was unexpectedly terminated`, `ORB SEED | … ignored`, `STATE | read failed`, `label prefix … already in use`.
15. **Test a restart.** After a few minutes, stop the instance and start it again (outside the windows in step 11). The log should show `STATE | restoring snapshot saved …`, which confirms that state is being saved on the cloud.
16. **Watch the first sessions.** One full day of `ORB DAY`, `ORB ARM`, `ORB RANGE done`, `BOA …`, `BOB …` and `GOTOBI …` lines (section 9) should be reviewed before the instance is left unattended.

### Changing things later

- **Parameters can only be changed while the instance is stopped.** The instance is stopped, *Modify parameters* is opened, the values are changed (or a new set is loaded), and the instance is run again.
- **The seed is refreshed** when ORB settings change or when a fresh start follows a long gap, using Part B. On a normal restart the saved state is used and the seed is ignored.
- **A new build of the cBot** is built, the cloud instance is stopped, and it is started again so that it runs the new version. The startup log is checked again (step 13).
- After any crash, open positions should be reviewed directly in cTrader. The bot's own safeguards (stop losses on every position, the duplicate-order guard, and no new orders after downtime during a range) are described in sections 5 and 7.

Sources: [Cloud features in cTrader](https://help.ctrader.com/ctrader-algo/documentation/cloud-features/), [Use cbotset files](https://help.ctrader.com/ctrader-algo/how-tos/cbots/use-cbotset-files/), [Manage instances](https://help.ctrader.com/cbots/how-tos/manage-instances/).

---

*Several strategies are ports of verified reference implementations (MQL5 experts and a Python tick back-tester). Where this document and the code disagree, the code is authoritative.*

---

## Contributing

Issues and pull requests are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md), keep changes focused, and include the reasoning and test evidence for strategy behaviour changes.

## License

Released under the [MIT License](LICENSE). MetaEq is provided "as is", without warranty of any kind. See [SECURITY.md](SECURITY.md) for reporting security issues.
