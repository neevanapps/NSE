# EXPLAIN (GENERIC_PLAN) for the statements the service issues, on the scratch database after the run (tables are small: plan shape, not timing, is the evidence)

## SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…

Full text: `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDelta", a."EnrichedSell", a."EnrichedUnknown", a."Expiry", a."GrossOfi", a."IvChange", a."IvEnd", a."IvStart", a."MetricsVersion", a."MicroDevTimeWeighted", a."NetOfi", a."OfiTransitions", a."OiDelta", a."OiEnd", a."OiStart", a."PriceChange", a."PriceEnd", a."PriceStart", a."QuoteAgeEndSeconds", a."SessionId", a."Side", a."StrictBuy", a."StrictDelta", a."StrictSell", a."StrictUnknown", a."Strike", a."TobTimeWeighted", a."TobUsableSeconds", a."Token", a."TotalQuantity", a."TradeUpdates", a."TradingSymbol", a."VegaChange", a."VegaEnd", a."VegaStart"  FROM adaptive_option_strike_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2 AND a."MetricsVersion" = $3`

```
Index Scan using "IX_adaptive_option_strike_bars_SessionId_BarSeq_Token_MetricsV~" on adaptive_option_strike_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2) AND (("MetricsVersion")::text = $3))
```

## SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…

Full text: `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDelta", a."EnrichedSell", a."EnrichedUnknown", a."Expiry", a."GrossOfi", a."IvChange", a."IvEnd", a."IvStart", a."MetricsVersion", a."MicroDevTimeWeighted", a."NetOfi", a."OfiTransitions", a."OiDelta", a."OiEnd", a."OiStart", a."PriceChange", a."PriceEnd", a."PriceStart", a."QuoteAgeEndSeconds", a."SessionId", a."Side", a."StrictBuy", a."StrictDelta", a."StrictSell", a."StrictUnknown", a."Strike", a."TobTimeWeighted", a."TobUsableSeconds", a."Token", a."TotalQuantity", a."TradeUpdates", a."TradingSymbol", a."VegaChange", a."VegaEnd", a."VegaStart"  FROM adaptive_option_strike_bars AS a  WHERE a."SessionId" = $1 AND a."Expiry" = $2 AND a."Strike" = ANY ($3) AND a."BarSeq" >= $4 AND a."BarSeq" <= $5`

```
Index Scan using "IX_adaptive_option_strike_bars_SessionId_BarSeq_Token_MetricsV~" on adaptive_option_strike_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" >= $4) AND ("BarSeq" <= $5))
  Filter: (("Expiry" = $2) AND ("Strike" = ANY ($3)))
```

## SELECT a."Id", a."BarSeq", a."CEActual", a."CEActualChange", a."CEExpected", a."CEExpectedChange", a."CEResidual", a."CEResidualPct", a."CenterStrike"…

Full text: `SELECT a."Id", a."BarSeq", a."CEActual", a."CEActualChange", a."CEExpected", a."CEExpectedChange", a."CEResidual", a."CEResidualPct", a."CenterStrike", a."CommonResidualPct", a."DirectionalResidualPct", a."EndAvailableAtUtc", a."FutureChangeFrom0930", a."FuturesRollingDirection", a."IsAvailable", a."MaxQuoteAgeSeconds", a."ModeledWeeklyUnderlying", a."PEActual", a."PEActualChange", a."PEExpected", a."PEExpectedChange", a."PEResidual", a."PEResidualPct", a."Relationship", a."ResidualDelta", a."ResidualDirection", a."SessionId", a."UnavailableReason", a."Variant"  FROM adaptive_option_residual_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2`

```
Bitmap Heap Scan on adaptive_option_residual_bars a
  Recheck Cond: (("SessionId" = $1) AND ("BarSeq" = $2))
  ->  Bitmap Index Scan on "IX_adaptive_option_residual_bars_SessionId_BarSeq_Variant"
        Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2))
```

## SELECT a."Id", a."BarCeQuantity", a."BarPeQuantity", a."BarSeq", a."CeActivityPerSecond", a."CeDeltaIv", a."CeIvEnd", a."CeIvStart", a."CeMicroDevTime…

Full text: `SELECT a."Id", a."BarCeQuantity", a."BarPeQuantity", a."BarSeq", a."CeActivityPerSecond", a."CeDeltaIv", a."CeIvEnd", a."CeIvStart", a."CeMicroDevTimeWeighted", a."CeMidDelta", a."CeMidEnd", a."CeMidStart", a."CeOfi", a."CeOiDelta", a."CeOiEnd", a."CeOiStart", a."CePosition", a."CenterStrike", a."DayCeVolume", a."DayPeVolume", a."DeltaSkew", a."IvSkewEnd", a."IvSkewStart", a."MetricsVersion", a."ObservationStartUtc", a."PeActivityPerSecond", a."PeDeltaIv", a."PeIvEnd", a."PeIvStart", a."PeMicroDevTimeWeighted", a."PeMidDelta", a."PeMidEnd", a."PeMidStart", a."PeOfi", a."PeOiDelta", a."PeOiEnd", a."PeOiStart", a."PePosition", a."RollCeQuantity", a."RollPeQuantity", a."RollVolPcr", a."SessionId", a."StraddleDelta", a."StraddleMidEnd", a."StraddleMidStart", a."TokensObserved", a."UnavailableReason", a."UniverseTokenCount", a."VolPcr"  FROM adaptive_options_supplemental_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2 AND a."MetricsVersion" = $3  LIMIT $4`

```
Limit
  ->  Index Scan using "IX_adaptive_options_supplemental_bars_SessionId_BarSeq_Metrics~" on adaptive_options_supplemental_bars a
        Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2) AND (("MetricsVersion")::text = $3))
```

## SELECT a."Id", a."BandAvailable", a."BandOiClose", a."BandOiOpen", a."BandPremiumIndexClose", a."BandPremiumIndexOpen", a."BandRolled", a."BandStrikes…

Full text: `SELECT a."Id", a."BandAvailable", a."BandOiClose", a."BandOiOpen", a."BandPremiumIndexClose", a."BandPremiumIndexOpen", a."BandRolled", a."BandStrikes", a."BarBandPriceChange", a."BarBandReturnPct", a."BarOiChange", a."BarOiChangePct", a."BarSeq", a."BarTradeUpdates", a."CenterStrike", a."ContractEnrichedBuy", a."ContractEnrichedDelta", a."ContractEnrichedDeltaRatio", a."ContractEnrichedSell", a."ContractEnrichedUnknown", a."ContractRollingActivityPerSecond", a."ContractRollingEnrichedDelta", a."ContractRollingEnrichedDeltaChange", a."ContractRollingEnrichedDeltaRatio", a."ContractRollingStrictAbsDeltaChange", a."ContractRollingStrictCoverage", a."ContractRollingStrictDelta", a."ContractRollingStrictDeltaRatioTotal", a."ContractStrictBuy", a."ContractStrictCoverage", a."ContractStrictDelta", a."ContractStrictDeltaRatioTotal", a."ContractStrictSell", a."ContractStrictUnknown", a."ContractTotalQuantity", a."DurationSeconds", a."EndAvailableAtUtc", a."NotionalEnrichedBuy", a."NotionalEnrichedDelta", a."NotionalEnrichedDeltaRatio", a."NotionalEnrichedSell", a."NotionalEnrichedUnknown", a."NotionalRollingActivityPerSecond", a."NotionalRollingEnrichedDelta", a."NotionalRollingEnrichedDeltaChange", a."NotionalRollingEnrichedDeltaRatio", a."NotionalRollingStrictAbsDeltaChange", a."NotionalRollingStrictCoverage", a."NotionalRollingStrictDelta", a."NotionalRollingStrictDeltaRatioTotal", a."NotionalStrictBuy", a."NotionalStrictCoverage", a."NotionalStrictDelta", a."NotionalStrictDeltaRatioTotal", a."NotionalStrictSell", a."NotionalStrictUnknown", a."NotionalTotal", a."PremiumNotionalOiAtClose", a."PremiumNotionalOiChange", a."RollingBandPriceChange", a."RollingEfficiency", a."RollingOiChange", a."RollingOiChangePct", a."RollingReturnPct", a."RollingTradeUpdates", a."SessionId", a."Side", a."StartAvailableAtUtc", a."UnavailableReason"  FROM adaptive_option_band_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2`

```
Index Scan using "IX_adaptive_option_band_bars_SessionId_BarSeq_Side" on adaptive_option_band_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2))
```

## SELECT a."Id", a."Efficiency", a."ElapsedSeconds", a."EndAvailableAtUtc", a."EndBarSeq", a."EndPrice", a."EnrichedBuyVolume", a."EnrichedDelta", a."En…

Full text: `SELECT a."Id", a."Efficiency", a."ElapsedSeconds", a."EndAvailableAtUtc", a."EndBarSeq", a."EndPrice", a."EnrichedBuyVolume", a."EnrichedDelta", a."EnrichedDeltaDirection", a."EnrichedDeltaRatio", a."EnrichedSellVolume", a."EnrichedUnknownVolume", a."FallbackShare", a."High", a."IsStrong", a."Low", a."OiChange", a."OiChangePct", a."OiEnd", a."OiStart", a."PathLength", a."PriceDirection", a."PriceDisplacement", a."PriceEnrichedDeltaAgree", a."PriceStrictDeltaAgree", a."ReturnBps", a."RollingEnrichedDeltaChange", a."RollingOiChangePctChange", a."RollingStrictAbsDeltaChange", a."RollingStrictDeltaChange", a."SessionId", a."SignedEfficiency", a."StartAvailableAtUtc", a."StartBarSeq", a."StartPrice", a."State", a."StrictBuyVolume", a."StrictDelta", a."StrictDeltaDirection", a."StrictDeltaRatioClassified", a."StrictDeltaRatioTotal", a."StrictDominanceEvolution", a."StrictQuoteCoverage", a."StrictSellVolume", a."StrictUnknownVolume", a."StrongBaseBarSeq", a."TradeUpdates", a."VolumePerSecond", a."Weak1BarSeq", a."WeakeningSequence", a."WindowBars", a."WindowRange", a."WindowVolume"  FROM adaptive_rolling_states AS a  WHERE a."SessionId" = $1 AND a."EndBarSeq" = $2  LIMIT $3`

```
Limit
  ->  Index Scan using "IX_adaptive_rolling_states_SessionId_EndBarSeq" on adaptive_rolling_states a
        Index Cond: (("SessionId" = $1) AND ("EndBarSeq" = $2))
```

## SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…

Full text: `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."EndAvailableAtUtc", a."EnrichedBuyVolume", a."EnrichedDelta", a."EnrichedDeltaRatio", a."EnrichedSellVolume", a."EnrichedUnknownVolume", a."FirstSourceTickId", a."High", a."LastSourceTickId", a."Low", a."Microprice", a."OiChange", a."OiClose", a."OiOpen", a."Open", a."SessionId", a."Spread", a."StartAvailableAtUtc", a."StrictBuyVolume", a."StrictCoverage", a."StrictDelta", a."StrictDeltaRatioTotal", a."StrictSellVolume", a."StrictUnknownVolume", a."TradeUpdates", a."Volume", a."Vwap"  FROM adaptive_future_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2  LIMIT $3`

```
Limit
  ->  Index Scan using "IX_adaptive_future_bars_SessionId_BarSeq" on adaptive_future_bars a
        Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2))
```

## SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", …

Full text: `SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", a."MicroDevEnd", a."MicroDevStart", a."MicroDevTimeWeighted", a."MicroDevUsableSeconds", a."Ofi", a."OfiTransitions", a."SessionId", a."TobChange", a."TobEnd", a."TobMax", a."TobMin", a."TobStart", a."TobTimeWeighted", a."TobUsableSeconds", a."ValidBookSeconds"  FROM adaptive_futures_supplemental_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2 AND a."MetricsVersion" = $3  LIMIT $4`

```
Limit
  ->  Index Scan using "IX_adaptive_futures_supplemental_bars_SessionId_BarSeq_Metrics~" on adaptive_futures_supplemental_bars a
        Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2) AND (("MetricsVersion")::text = $3))
```

## SELECT a."Id", a."BarSeq", a."BasisEnd", a."BasisStart", a."BasisStateChanges", a."BasisTimeWeighted", a."CoveredSeconds", a."DeltaBasis", a."MetricsV…

Full text: `SELECT a."Id", a."BarSeq", a."BasisEnd", a."BasisStart", a."BasisStateChanges", a."BasisTimeWeighted", a."CoveredSeconds", a."DeltaBasis", a."MetricsVersion", a."SessionId", a."SpotAgeEndSeconds", a."SpotAgeMaxSeconds", a."SpotAgeStartSeconds", a."Status", a."UncoveredSeconds"  FROM adaptive_basis_supplemental_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2 AND a."MetricsVersion" = $3  LIMIT $4`

```
Limit
  ->  Seq Scan on adaptive_basis_supplemental_bars a
        Filter: (("SessionId" = $1) AND ("BarSeq" = $2) AND (("MetricsVersion")::text = $3))
```

## SELECT a."Id", a."AtmStrike", a."BarSeq", a."SessionId", a."Spot", a."UnavailableReason", a."Version" FROM adaptive_bar_close_atm AS a WHERE a."Sessio…

Full text: `SELECT a."Id", a."AtmStrike", a."BarSeq", a."SessionId", a."Spot", a."UnavailableReason", a."Version"  FROM adaptive_bar_close_atm AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2 AND a."Version" = $3  LIMIT $4`

```
Limit
  ->  Seq Scan on adaptive_bar_close_atm a
        Filter: (("SessionId" = $1) AND ("BarSeq" = $2) AND (("Version")::text = $3))
```

## SELECT a."Id", a."BarSeq", a."Digests", a."MetricsVersion", a."SessionId", a."TokenCount", a."VerifiedAtUtc" FROM adaptive_strike_attestation AS a WHE…

Full text: `SELECT a."Id", a."BarSeq", a."Digests", a."MetricsVersion", a."SessionId", a."TokenCount", a."VerifiedAtUtc"  FROM adaptive_strike_attestation AS a  WHERE a."SessionId" = $1 AND a."BarSeq" = $2 AND a."MetricsVersion" = $3  LIMIT $4`

```
Limit
  ->  Index Scan using "IX_adaptive_strike_attestation_SessionId_BarSeq_MetricsVersion" on adaptive_strike_attestation a
        Index Cond: (("SessionId" = $1) AND ("BarSeq" = $2) AND (("MetricsVersion")::text = $3))
```

## SELECT a."Id", a."AtmResidualDirectionalPct", a."BandResidualDirectionalPct", a."CEOiStrongBase", a."CEOiTrigger", a."EntryAsk", a."EntryBid", a."Entr…

Full text: `SELECT a."Id", a."AtmResidualDirectionalPct", a."BandResidualDirectionalPct", a."CEOiStrongBase", a."CEOiTrigger", a."EntryAsk", a."EntryBid", a."EntryQuoteLatencySeconds", a."EntryQuoteTimestampUtc", a."ExitAsk", a."ExitBid", a."ExitLatencySeconds", a."ExitTimestampUtc", a."ExpiryDate", a."FuturesH5Move", a."H5TargetBarSeq", a."HoldingSeconds", a."MaePointsExecutableBid", a."MfePointsExecutableBid", a."OiGatePassed", a."OldTrendDirection", a."OptionSide", a."PEOiStrongBase", a."PEOiTrigger", a."PairOiChange", a."PairOiChangePct", a."PairOiStrongBase", a."PairOiTrigger", a."PnlPoints", a."ResidualSupportsReversalDiagnostic", a."ReturnPct", a."ReversalDirection", a."SelectionPolicy", a."SessionId", a."Status", a."StrictNoTurnDiagnostic", a."Strike", a."StrongBaseBarSeq", a."Token", a."TradingSymbol", a."TriggerBarSeq", a."TriggerTimestampUtc", a."UnavailableReason", a."Weak1BarSeq"  FROM adaptive_weak2_observations AS a  WHERE a."SessionId" = $1 AND a."Status" = $3 AND a."H5TargetBarSeq" <= $2  ORDER BY a."TriggerBarSeq"`

```
Index Scan using "IX_adaptive_weak2_observations_SessionId_TriggerBarSeq" on adaptive_weak2_observations a
  Index Cond: ("SessionId" = $1)
  Filter: (("H5TargetBarSeq" <= $2) AND ("Status" = $3))
```

## SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…

Full text: `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."EndAvailableAtUtc", a."EnrichedBuyVolume", a."EnrichedDelta", a."EnrichedDeltaRatio", a."EnrichedSellVolume", a."EnrichedUnknownVolume", a."FirstSourceTickId", a."High", a."LastSourceTickId", a."Low", a."Microprice", a."OiChange", a."OiClose", a."OiOpen", a."Open", a."SessionId", a."Spread", a."StartAvailableAtUtc", a."StrictBuyVolume", a."StrictCoverage", a."StrictDelta", a."StrictDeltaRatioTotal", a."StrictSellVolume", a."StrictUnknownVolume", a."TradeUpdates", a."Volume", a."Vwap"  FROM adaptive_future_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" >= $2 AND a."BarSeq" <= $3  ORDER BY a."BarSeq"`

```
Index Scan using "IX_adaptive_future_bars_SessionId_BarSeq" on adaptive_future_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" >= $2) AND ("BarSeq" <= $3))
```

## SELECT a."BarSeq", a."Digests" FROM adaptive_strike_attestation AS a WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2 AND a."BarSeq" <= $3

Full text: `SELECT a."BarSeq", a."Digests"  FROM adaptive_strike_attestation AS a  WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2 AND a."BarSeq" <= $3`

```
Seq Scan on adaptive_strike_attestation a
  Filter: (("BarSeq" <= $3) AND ("SessionId" = $1) AND (("MetricsVersion")::text = $2))
```

## SELECT $2 FROM ONLY "public"."adaptive_sessions" x WHERE "Id" OPERATOR(pg_catalog.=) $1 FOR KEY SHARE OF x

Full text: `SELECT $2 FROM ONLY "public"."adaptive_sessions" x WHERE "Id" OPERATOR(pg_catalog.=) $1 FOR KEY SHARE OF x`

```
LockRows
  ->  Index Scan using "PK_adaptive_sessions" on adaptive_sessions x
        Index Cond: ("Id" = $1)
```

## SELECT a."Id", a."CurrentPartialBarStartedAtUtc", a."CurrentPartialBarVolume", a."LastCompletedBarSeq", a."LastError", a."LastHeartbeatUtc", a."LastPr…

Full text: `SELECT a."Id", a."CurrentPartialBarStartedAtUtc", a."CurrentPartialBarVolume", a."LastCompletedBarSeq", a."LastError", a."LastHeartbeatUtc", a."LastProcessedSourceAvailableAtUtc", a."LastProcessedSourceTickId", a."LastRecoveryCompletedUtc", a."LastRecoveryProgressUtc", a."LastRecoveryReconciledBars", a."LastRecoveryStartedUtc", a."RecoveryBarsReplayed", a."RecoveryFailureCount", a."RecoveryPersistedBarsAtStart", a."RecoveryPhase", a."RecoveryReplayedThroughUtc", a."RecoveryTicksProcessed", a."RuntimeStatus", a."SessionId"  FROM adaptive_observer_runtime AS a  WHERE a."SessionId" = $1  LIMIT $2`

```
Limit
  ->  Seq Scan on adaptive_observer_runtime a
        Filter: ("SessionId" = $1)
```

## SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", …

Full text: `SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", a."MicroDevEnd", a."MicroDevStart", a."MicroDevTimeWeighted", a."MicroDevUsableSeconds", a."Ofi", a."OfiTransitions", a."SessionId", a."TobChange", a."TobEnd", a."TobMax", a."TobMin", a."TobStart", a."TobTimeWeighted", a."TobUsableSeconds", a."ValidBookSeconds"  FROM adaptive_futures_supplemental_bars AS a  WHERE a."SessionId" = $1 AND (a."MetricsVersion" = $2 OR a."MetricsVersion" = $3) AND a."BarSeq" = ANY ($4)`

```
Bitmap Heap Scan on adaptive_futures_supplemental_bars a
  Recheck Cond: (("SessionId" = $1) AND ("BarSeq" = ANY ($4)) AND ((("MetricsVersion")::text = $2) OR (("MetricsVersion")::text = $3)))
  ->  Bitmap Index Scan on "IX_adaptive_futures_supplemental_bars_SessionId_BarSeq_Metrics~"
        Index Cond: (("SessionId" = $1) AND ("BarSeq" = ANY ($4)) AND (("MetricsVersion")::text = ANY (ARRAY[$2, $3])))
```

## SELECT a."Id", a."AtmRuleVersion", a."BaseBarVolume", a."BuildUtc", a."CreatedAtUtc", a."EstimatedFullDayVolume", a."EstimatorInputOpeningVolume", a."…

Full text: `SELECT a."Id", a."AtmRuleVersion", a."BaseBarVolume", a."BuildUtc", a."CreatedAtUtc", a."EstimatedFullDayVolume", a."EstimatorInputOpeningVolume", a."EstimatorIntercept", a."EstimatorName", a."EstimatorSlope", a."Future0930", a."FutureExpiry", a."FutureSymbol", a."FutureToken", a."IsHistoricalSeed", a."LotSize", a."MedianOpeningSampleCount", a."ModelVersion", a."ObservationStartUtc", a."OpeningCoverageMinutes", a."OpeningVolume", a."OpeningWindowEndUtc", a."OpeningWindowStartUtc", a."OptionUniverseJson", a."ResidualAnchorCompletedAtUtc", a."ResidualCenterStrike", a."RiskFreeRate", a."RollingWindowBars", a."RollingWindowVolume", a."RoundingLots", a."SourceBranch", a."SourceCommitSha", a."StrongQuantile", a."StrongThreshold", a."StrongThresholdPriorStateCount", a."SyntheticWeeklyUnderlying0930", a."TargetBarsPerDay", a."TradeDate", a."UsesMedianOpeningFallback", a."WeeklyOptionExpiry"  FROM adaptive_sessions AS a  WHERE a."TradeDate" = $1 AND a."ModelVersion" IN ($2 /*, ... */)  ORDER BY a."Id" DESC  LIMIT $3`

```
Limit
  ->  Sort
        Sort Key: "Id" DESC
        ->  Index Scan using "IX_adaptive_sessions_TradeDate_ModelVersion" on adaptive_sessions a
              Index Cond: (("TradeDate" = $1) AND (("ModelVersion")::text = $2))
```

## SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…

Full text: `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."EndAvailableAtUtc", a."EnrichedBuyVolume", a."EnrichedDelta", a."EnrichedDeltaRatio", a."EnrichedSellVolume", a."EnrichedUnknownVolume", a."FirstSourceTickId", a."High", a."LastSourceTickId", a."Low", a."Microprice", a."OiChange", a."OiClose", a."OiOpen", a."Open", a."SessionId", a."Spread", a."StartAvailableAtUtc", a."StrictBuyVolume", a."StrictCoverage", a."StrictDelta", a."StrictDeltaRatioTotal", a."StrictSellVolume", a."StrictUnknownVolume", a."TradeUpdates", a."Volume", a."Vwap"  FROM adaptive_future_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" <= $2 AND a."BarSeq" > $3`

```
Index Scan using "IX_adaptive_future_bars_SessionId_BarSeq" on adaptive_future_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" <= $2) AND ("BarSeq" > $3))
```

## SELECT a."BarSeq", a."CenterStrike", a."BandAvailable" FROM adaptive_option_band_bars AS a WHERE a."SessionId" = $1 AND a."BarSeq" >= $2 AND a."BarSeq…

Full text: `SELECT a."BarSeq", a."CenterStrike", a."BandAvailable"  FROM adaptive_option_band_bars AS a  WHERE a."SessionId" = $1 AND a."BarSeq" >= $2 AND a."BarSeq" <= $3 AND a."Side" = $4`

```
Index Scan using "IX_adaptive_option_band_bars_SessionId_Side_BarSeq" on adaptive_option_band_bars a
  Index Cond: (("SessionId" = $1) AND ("Side" = $4) AND ("BarSeq" >= $2) AND ("BarSeq" <= $3))
```

## SELECT a."SessionId", a."BarSeq", a."PublishedAtUtc", a."UnverifiedReason", a."Verified" FROM adaptive_bar_publications AS a WHERE a."SessionId" = $1 …

Full text: `SELECT a."SessionId", a."BarSeq", a."PublishedAtUtc", a."UnverifiedReason", a."Verified"  FROM adaptive_bar_publications AS a  WHERE a."SessionId" = $1 AND a."BarSeq" > $2  ORDER BY a."BarSeq"`

```
Sort
  Sort Key: "BarSeq"
  ->  Seq Scan on adaptive_bar_publications a
        Filter: (("BarSeq" > $2) AND ("SessionId" = $1))
```

## SELECT count(*)::int FROM adaptive_future_bars AS a WHERE a."SessionId" = $1

Full text: `SELECT count(*)::int  FROM adaptive_future_bars AS a  WHERE a."SessionId" = $1`

```
Aggregate
  ->  Seq Scan on adaptive_future_bars a
        Filter: ("SessionId" = $1)
```

## SELECT EXISTS ( SELECT $3 FROM adaptive_future_bars AS a WHERE a."SessionId" = $1 AND a."BarSeq" > $2)

Full text: `SELECT EXISTS (      SELECT $3      FROM adaptive_future_bars AS a      WHERE a."SessionId" = $1 AND a."BarSeq" > $2)`

```
Result
  InitPlan 1
    ->  Seq Scan on adaptive_future_bars a
          Filter: (("BarSeq" > $2) AND ("SessionId" = $1))
```

## SELECT a."Id", a."MetricsVersion", a."ResolutionProvenance", a."ResolvedAtUtc", a."SessionId", a."SpotSymbol", a."SpotToken" FROM adaptive_session_sup…

Full text: `SELECT a."Id", a."MetricsVersion", a."ResolutionProvenance", a."ResolvedAtUtc", a."SessionId", a."SpotSymbol", a."SpotToken"  FROM adaptive_session_supplemental AS a  WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2  LIMIT $3`

```
Limit
  ->  Index Scan using "IX_adaptive_session_supplemental_SessionId_MetricsVersion" on adaptive_session_supplemental a
        Index Cond: (("SessionId" = $1) AND (("MetricsVersion")::text = $2))
```

## SELECT a."BarSeq" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."Version" = $3 AND a."BarSeq" = ANY ($4)

Full text: `SELECT a."BarSeq"  FROM adaptive_projection_health AS a  WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."Version" = $3 AND a."BarSeq" = ANY ($4)`

```
Index Only Scan using "IX_adaptive_projection_health_SessionId_Component_Version_BarS~" on adaptive_projection_health a
  Index Cond: (("SessionId" = $1) AND ("Component" = $2) AND ("Version" = $3) AND ("BarSeq" = ANY ($4)))
```

## SELECT a."Id", a."AskNotionalEventSum", a."AskNotionalTimeWeighted", a."BarSeconds", a."BarSeq", a."BidNotionalEventSum", a."BidNotionalTimeWeighted",…

Full text: `SELECT a."Id", a."AskNotionalEventSum", a."AskNotionalTimeWeighted", a."BarSeconds", a."BarSeq", a."BidNotionalEventSum", a."BidNotionalTimeWeighted", a."Depth5InvalidSeconds", a."Depth5NoDepthSeconds", a."Depth5StaleSeconds", a."Depth5SupersededSeconds", a."Depth5UnobservedSeconds", a."Depth5UsableSeconds", a."DepthImb5TimeWeighted", a."Expiry", a."FeedGapEvents", a."GrossOfi5", a."InvalidSnapshots", a."MetricsVersion", a."MicroDev5EventSum", a."MicroDev5TimeWeighted", a."NoDepthEvents", a."Ofi5", a."Ofi5BaselineResets", a."Ofi5BridgedGapSeconds", a."Ofi5BridgedNet", a."Ofi5BridgedTransitions", a."Ofi5DirectTransitions", a."Ofi5Transitions", a."RepeatSnapshotsIgnored", a."SessionId", a."Side", a."SnapshotEvents", a."Strike", a."SupersededMarkers", a."Tob5EventSum", a."Tob5TimeWeighted", a."Token", a."TradingSymbol", a."ValidDepthEvents", a."ValidMicroDev5Events"  FROM adaptive_options_depth5_bars AS a  WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2 AND a."BarSeq" >= $3 AND a."BarSeq" <= $4 AND a."Token" = ANY ($5)  ORDER BY a."BarSeq", a."Token"`

```
Index Scan using "IX_adaptive_options_depth5_bars_SessionId_BarSeq_Token_Metrics~" on adaptive_options_depth5_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" >= $3) AND ("BarSeq" <= $4) AND (("Token")::text = ANY ($5)) AND (("MetricsVersion")::text = $2))
```

## SELECT a."BarSeq", a."Version", a."Detail" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."BarSeq" <= $3

Full text: `SELECT a."BarSeq", a."Version", a."Detail"  FROM adaptive_projection_health AS a  WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."BarSeq" <= $3`

```
Index Scan using "IX_adaptive_projection_health_SessionId_Component_Version_BarS~" on adaptive_projection_health a
  Index Cond: (("SessionId" = $1) AND (("Component")::text = $2) AND ("BarSeq" <= $3))
```

## SELECT a."TriggerBarSeq" FROM adaptive_weak2_observations AS a WHERE a."SessionId" = $1

Full text: `SELECT a."TriggerBarSeq"  FROM adaptive_weak2_observations AS a  WHERE a."SessionId" = $1`

```
Index Only Scan using "IX_adaptive_weak2_observations_SessionId_TriggerBarSeq" on adaptive_weak2_observations a
  Index Cond: ("SessionId" = $1)
```

## SELECT a."Id", a."AskNotionalEventSum", a."AskNotionalTimeWeighted", a."BarSeconds", a."BarSeq", a."BidNotionalEventSum", a."BidNotionalTimeWeighted",…

Full text: `SELECT a."Id", a."AskNotionalEventSum", a."AskNotionalTimeWeighted", a."BarSeconds", a."BarSeq", a."BidNotionalEventSum", a."BidNotionalTimeWeighted", a."Depth5InvalidSeconds", a."Depth5NoDepthSeconds", a."Depth5StaleSeconds", a."Depth5SupersededSeconds", a."Depth5UnobservedSeconds", a."Depth5UsableSeconds", a."DepthImb5TimeWeighted", a."FeedGapEvents", a."GrossOfi5", a."InvalidSnapshots", a."MetricsVersion", a."MicroDev5EventSum", a."MicroDev5TimeWeighted", a."NoDepthEvents", a."Ofi5", a."Ofi5BaselineResets", a."Ofi5BridgedGapSeconds", a."Ofi5BridgedNet", a."Ofi5BridgedTransitions", a."Ofi5DirectTransitions", a."Ofi5Transitions", a."RepeatSnapshotsIgnored", a."SessionId", a."SnapshotEvents", a."SupersededMarkers", a."Tob5EventSum", a."Tob5TimeWeighted", a."ValidDepthEvents", a."ValidMicroDev5Events"  FROM adaptive_futures_depth5_bars AS a  WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2 AND a."BarSeq" = ANY ($3)`

```
Index Scan using "IX_adaptive_futures_depth5_bars_SessionId_BarSeq_MetricsVersion" on adaptive_futures_depth5_bars a
  Index Cond: (("SessionId" = $1) AND ("BarSeq" = ANY ($3)) AND (("MetricsVersion")::text = $2))
```

## SELECT a."BarSeq" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."Version" = $3 AND a."BarSeq" <= $4

Full text: `SELECT a."BarSeq"  FROM adaptive_projection_health AS a  WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."Version" = $3 AND a."BarSeq" <= $4`

```
Index Only Scan using "IX_adaptive_projection_health_SessionId_Component_Version_BarS~" on adaptive_projection_health a
  Index Cond: (("SessionId" = $1) AND ("Component" = $2) AND ("Version" = $3) AND ("BarSeq" <= $4))
```

## SELECT a."Id", a."AtmResidualDirectionalPct", a."BandResidualDirectionalPct", a."CEOiStrongBase", a."CEOiTrigger", a."EntryAsk", a."EntryBid", a."Entr…

Full text: `SELECT a."Id", a."AtmResidualDirectionalPct", a."BandResidualDirectionalPct", a."CEOiStrongBase", a."CEOiTrigger", a."EntryAsk", a."EntryBid", a."EntryQuoteLatencySeconds", a."EntryQuoteTimestampUtc", a."ExitAsk", a."ExitBid", a."ExitLatencySeconds", a."ExitTimestampUtc", a."ExpiryDate", a."FuturesH5Move", a."H5TargetBarSeq", a."HoldingSeconds", a."MaePointsExecutableBid", a."MfePointsExecutableBid", a."OiGatePassed", a."OldTrendDirection", a."OptionSide", a."PEOiStrongBase", a."PEOiTrigger", a."PairOiChange", a."PairOiChangePct", a."PairOiStrongBase", a."PairOiTrigger", a."PnlPoints", a."ResidualSupportsReversalDiagnostic", a."ReturnPct", a."ReversalDirection", a."SelectionPolicy", a."SessionId", a."Status", a."StrictNoTurnDiagnostic", a."Strike", a."StrongBaseBarSeq", a."Token", a."TradingSymbol", a."TriggerBarSeq", a."TriggerTimestampUtc", a."UnavailableReason", a."Weak1BarSeq"  FROM adaptive_weak2_observations AS a  WHERE a."SessionId" = $1 AND a."Status" = $2  ORDER BY a."TriggerBarSeq"`

```
Index Scan using "IX_adaptive_weak2_observations_SessionId_TriggerBarSeq" on adaptive_weak2_observations a
  Index Cond: ("SessionId" = $1)
  Filter: ("Status" = $2)
```

