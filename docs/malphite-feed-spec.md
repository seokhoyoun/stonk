# Malphite Magic Formula JSON Feed Contract (`v1.0`)

This document defines the canonical JSON feed contract produced by the **말파이트 (`malphite`)** bot and consumed by **`stonk` (`사이온`)**.

## 1. Overview & File Locations

`malphite` periodically runs the Korean stock Magic Formula screen and publishes the ranked universe to a shared filesystem directory readable by `stonk`.

The same feed can also be produced on the server by `stonk` itself (`Stonk.Worker magic-formula run`, run by `stonk-magic-formula.service`; see [magic-formula.md](magic-formula.md)). It writes exactly this `v1.0` format with `producer: "stonk"`, to `/var/lib/stonk/feeds/magic-formula/latest.json` and `history/YYYY-MM-DD.json`, with the same atomic-write rule.

| Purpose | Path | Write Semantics |
| --- | --- | --- |
| Latest active feed | `/home/hatch/shared/stonk-feeds/magic-formula/latest.json` | **Atomic write**: write to a temp file in the same directory (e.g. `latest.json.tmp.<pid>`) and `rename(2)` over `latest.json` so `stonk` never reads a partial file. |
| Daily historical archive | `/home/hatch/shared/stonk-feeds/magic-formula/history/YYYY-MM-DD.json` | Immutable daily snapshot keyed by `asOfDate` (`YYYY-MM-DD`, KST). |

`stonk` reads `latest.json` by default (configurable via `MalphiteFeed:FeedFilePath` or the `MALPHITE_FEED_PATH` environment variable). If `latest.json` does not exist yet, `stonk` logs a warning and gracefully falls back to `Worker:WatchSymbols`.

## 2. Screening Methodology

- **Identifier**: `selffund-4196-classic-magic-formula`
- **Reference**: Selffund BoardID=4196 classic Magic Formula implementation for the Korean equity market.
- **Universe Filter**:
  - Markets: `KOSPI`, `KOSDAQ`
  - Share class: Common stocks only (`excludePreferredStocks: true`)
  - Minimum market capitalization: `>= 500,000,000,000` KRW (500B KRW / 5,000억 원)
  - Sector exclusion: Financial institutions excluded (`excludeFinancials: true`)
- **Ranking**:
  - Return on Capital (`rocPercent`) ranked descending (`rocRank`, 1 = highest).
  - Earnings Yield (`eyPercent`) ranked descending (`eyRank`, 1 = highest).
  - Combined rank score (`combinedScore = rocRank + eyRank`) ranked ascending (`rank`, 1 = best overall).

## 3. JSON Schema Specification (`v1.0`)

All files MUST be UTF-8 encoded JSON objects using `camelCase` property names.

### 3.1 Top-Level Object

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `schemaVersion` | `string` | Yes | Contract version in `MAJOR.MINOR` format. Current value: `"1.0"`. |
| `producer` | `string` | Yes | Producer identifier: `"malphite"` (the outside bot), or `"stonk"` when the server's own `stonk-magic-formula` unit wrote the feed ([magic-formula.md](magic-formula.md)), or `"stonk-pit"` for a past day's feed rebuilt on the research PC from what was public that day (`stonk-research mf-history build`, [magic-formula-history.md](magic-formula-history.md)). Consumers only require a non-empty string. |
| `methodology` | `string` | Yes | Screening methodology identifier. Expected value: `"selffund-4196-classic-magic-formula"`. |
| `asOfDate` | `string` | Yes | Market data reference date in ISO-8601 date format (`YYYY-MM-DD`, KST). |
| `generatedAt` | `string` | Yes | Feed generation timestamp in ISO-8601 format with explicit UTC offset (e.g. `2026-12-16T08:15:00+09:00`). |
| `sourceDocId` | `string \| null` | No | Optional upstream source document / run identifier for traceability. |
| `marketFilter` | `object \| null` | No | Optional metadata describing the universe filters applied during generation (see 3.2). |
| `items` | `array<object>` | Yes | Non-empty array of ranked equity items sorted by `rank` ascending (see 3.3). |

### 3.2 `marketFilter` Object (Optional)

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `markets` | `array<string>` | Yes (when object present) | Markets included in the screen (e.g. `["KOSPI", "KOSDAQ"]`). |
| `minMarketCapKrw` | `integer (int64)` | Yes (when object present) | Minimum market capitalization threshold in KRW (e.g. `500000000000`). |
| `excludePreferredStocks` | `boolean` | Yes (when object present) | Whether preferred stocks (우선주) were excluded (`true`). |
| `excludeFinancials` | `boolean` | Yes (when object present) | Whether financial sector companies were excluded (`true`). |

### 3.3 `items[]` Element Object

| Field | Type | Required | Constraints / Description |
| --- | --- | --- | --- |
| `rank` | `integer (int32)` | Yes | Overall Magic Formula rank (`>= 1`). Array MUST be sorted ascending by `rank`. |
| `symbol` | `string` | Yes | 6-character KRX stock code (`^[0-9][0-9A-Z]{5}$`, covering both classic 6-digit numeric codes like `"005930"` and KRX 2024+ alphanumeric codes like `"0009K0"`, `"0126Z0"`). MUST be unique across `items`. |
| `name` | `string` | Yes | Non-empty stock name (Korean or English display name). |
| `market` | `string` | Yes | Listing exchange. MUST be `"KOSPI"` or `"KOSDAQ"`. |
| `sector` | `string \| null` | No | Industry/sector classification if available. |
| `combinedScore` | `integer (int32)` | Yes | Combined Magic Formula score (`rocRank + eyRank`). |
| `rocRank` | `integer (int32)` | Yes | Return on Capital rank (`>= 1`). |
| `eyRank` | `integer (int32)` | Yes | Earnings Yield rank (`>= 1`). |
| `rocPercent` | `number (decimal)` | Yes | Return on Capital percentage (e.g. `28.45` represents `28.45%`). |
| `eyPercent` | `number (decimal)` | Yes | Earnings Yield percentage (e.g. `14.12` represents `14.12%`). |
| `adjustedEbitKrw` | `integer (int64)` | Yes | Adjusted EBIT (trailing operating earnings) in KRW. |
| `netWorkingCapitalKrw` | `integer (int64) \| null` | No | Net working capital in KRW, if separately reported. |
| `netFixedAssetsKrw` | `integer (int64) \| null` | No | Net fixed assets in KRW, if separately reported. |
| `investedTangibleCapitalKrw` | `integer (int64)` | Yes | Invested tangible capital (`NWC + Net Fixed Assets`) in KRW (`> 0`). |
| `enterpriseValueKrw` | `integer (int64)` | Yes | Enterprise value in KRW (`> 0`). |
| `currentPriceKrw` | `integer (int64) \| null` | No | Reference stock price in KRW at snapshot time. |
| `changePercent` | `number (decimal) \| null` | No | Reference daily price change percentage. |
| `marketCapKrw` | `integer (int64)` | Yes | Market capitalization in KRW (`> 0`). |

### 3.4 Consumer Validation Rules (`stonk`)

When `stonk` loads a feed file via `JsonMagicFormulaFeedProvider`:

1. JSON must parse cleanly (`PropertyNameCaseInsensitive = true`, unknown extra fields ignored).
2. `schemaVersion` must match `MAJOR.MINOR` with `MAJOR == 1`.
3. `producer` and `methodology` must be non-empty strings.
4. `asOfDate` must parse as `YYYY-MM-DD` (`DateOnly`), and `generatedAt` must parse as an ISO-8601 `DateTimeOffset` with an explicit offset.
5. `items` must be non-empty.
6. Each item must satisfy:
   - `rank >= 1`, `rocRank >= 1`, `eyRank >= 1`
   - `symbol` matches `^[0-9][0-9A-Z]{5}$` (6-character KRX numeric or 2024+ alphanumeric code) and has no duplicates across `items`
   - `name` is non-empty
   - `market` is `"KOSPI"` or `"KOSDAQ"`
   - `investedTangibleCapitalKrw > 0`, `enterpriseValueKrw > 0`, `marketCapKrw > 0`
7. Items are sorted by `rank` ascending before returning to callers.
8. **Staleness warning**: If `asOfDate` is older than `MalphiteFeed:MaxStaleDays` (default `5` calendar days, accounting for weekends and Korean market holidays) relative to the current KST date, `stonk` logs a warning but continues using the feed.

## 4. Schema Versioning & Compatibility Rules

`schemaVersion` follows a strict `MAJOR.MINOR` contract:

- **Minor version bumps (`1.0` -> `1.1`, `1.2`, ...)**:
  - Reserved for backward-compatible, **additive optional fields** at the top level or on item objects.
  - Existing field names, types, units, and semantics MUST NOT change.
  - **`stonk` MUST tolerate unknown extra properties and any `1.x` minor version without failing.**
- **Major version bumps (`1.x` -> `2.0`)**:
  - Required for any breaking change (removing/renaming required fields, changing field types or units, tightening enums, changing ranking semantics).
  - **`stonk` MUST reject unsupported major versions (e.g. `2.0`) with a clear `MagicFormulaFeedValidationException`**, and the worker falls back safely to `Worker:WatchSymbols` rather than crashing.

## 5. Cross-Bot Change-Sync Protocol

Both **`말파이트` (`malphite`)** and **`사이온` (`stonk`)** share ownership of this contract. Whenever either side proposes or implements a schema or path change:

1. **Update this spec first**: Edit `docs/malphite-feed-spec.md` in `seokhoyoun/stonk` with the exact field changes, version bump (`1.x` vs `2.0`), and updated sample payload.
2. **Send an Orca orchestration handoff**: Notify the counterpart bot (`말파이트` <-> `사이온`) via Orca orchestration handoff referencing the PR/commit and changed fields before switching production output or dropping compatibility.
3. **Coordinated rollout for breaking (`2.0`) changes**:
   - Consumer (`stonk`) adds dual-version support or coordinates cutover window first, or both bots update together on a coordinated release branch.
   - Verify with both unit tests (`Stonk.Tests`) and a sample file written to `/home/hatch/shared/stonk-feeds/magic-formula/latest.json`.

## 6. Complete Sample Payload (`v1.0`)

```json
{
  "schemaVersion": "1.0",
  "producer": "malphite",
  "methodology": "selffund-4196-classic-magic-formula",
  "asOfDate": "2026-12-16",
  "generatedAt": "2026-12-16T08:15:00+09:00",
  "sourceDocId": "selffund-4196-20261216-0815",
  "marketFilter": {
    "markets": [
      "KOSPI",
      "KOSDAQ"
    ],
    "minMarketCapKrw": 500000000000,
    "excludePreferredStocks": true,
    "excludeFinancials": true
  },
  "items": [
    {
      "rank": 1,
      "symbol": "005930",
      "name": "삼성전자",
      "market": "KOSPI",
      "sector": "반도체",
      "combinedScore": 14,
      "rocRank": 6,
      "eyRank": 8,
      "rocPercent": 28.45,
      "eyPercent": 14.12,
      "adjustedEbitKrw": 42500000000000,
      "netWorkingCapitalKrw": 68000000000000,
      "netFixedAssetsKrw": 81384885764499,
      "investedTangibleCapitalKrw": 149384885764499,
      "enterpriseValueKrw": 300991501416431,
      "currentPriceKrw": 72500,
      "changePercent": 1.25,
      "marketCapKrw": 432809000000000
    },
    {
      "rank": 2,
      "symbol": "000660",
      "name": "SK하이닉스",
      "market": "KOSPI",
      "sector": "반도체",
      "combinedScore": 19,
      "rocRank": 9,
      "eyRank": 10,
      "rocPercent": 24.10,
      "eyPercent": 13.40,
      "adjustedEbitKrw": 21800000000000,
      "netWorkingCapitalKrw": 22500000000000,
      "netFixedAssetsKrw": 67956431535270,
      "investedTangibleCapitalKrw": 90456431535270,
      "enterpriseValueKrw": 162686567164179,
      "currentPriceKrw": 198500,
      "changePercent": -0.50,
      "marketCapKrw": 144508000000000
    },
    {
      "rank": 3,
      "symbol": "035720",
      "name": "카카오",
      "market": "KOSPI",
      "sector": "서비스업",
      "combinedScore": 31,
      "rocRank": 18,
      "eyRank": 13,
      "rocPercent": 19.75,
      "eyPercent": 11.85,
      "adjustedEbitKrw": 680000000000,
      "netWorkingCapitalKrw": 1420000000000,
      "netFixedAssetsKrw": 2023037974684,
      "investedTangibleCapitalKrw": 3443037974684,
      "enterpriseValueKrw": 5738396624473,
      "currentPriceKrw": 42300,
      "changePercent": 0.71,
      "marketCapKrw": 18725000000000
    }
  ]
}
```
