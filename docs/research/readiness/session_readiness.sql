-- Historical tick database readiness for ONE authorized session (:day). Read-only, bounded, counts and flags only: no tick values leave the database.
-- ONE SELECT statement (WITH ... AS MATERIALIZED): the read-only transaction forbids CREATE TABLE AS (even for temporary tables), so no table is created and the day's ticks are scanned once.
-- Scope: the designated NIFTY instruments only (see CTEs ins/fut/wk); every window function is partitioned by Token. Section 'master' reports what the day's instrument master holds and what was excluded.
-- Output (CSV): sec,cls,metric,val. The last row is ('end','','complete','1'); a report without it is incomplete. Regular session window 09:15:00-15:30:00 IST.
-- Run by Check-HistoricalTicks.ps1 for authorized dates only. Semantics are those of the first version of this file.
SET default_transaction_read_only = on;
SET statement_timeout = '600s';
SET lock_timeout = '2s';
WITH master AS MATERIALIZED (
  SELECT "Token", "Underlying", "InstrumentType", "ExpiryDate", "StrikePrice" FROM instruments WHERE "AsOfDate" = :'day'::date
), fut AS MATERIALIZED (
  -- the designated future: the production rule (NIFTY only, nearest expiry; LiveFeatureEngine and the exporter's Stage1.ResolveAsync)
  SELECT "Token" FROM master WHERE "Underlying" = 'NIFTY' AND "InstrumentType" = 1 ORDER BY "ExpiryDate" LIMIT 1
), wk AS MATERIALIZED (
  SELECT min("ExpiryDate") AS expiry FROM master WHERE "Underlying" = 'NIFTY' AND "InstrumentType" = 2 AND "ExpiryDate" IS NOT NULL AND "StrikePrice" IS NOT NULL
), ins AS MATERIALIZED (
  -- exactly the exporter's frozen token set: the designated future, NIFTY spot and India VIX, and every NIFTY option of the nearest (weekly) expiry
  SELECT m."Token", CASE WHEN m."Token" = '26000' THEN 'spot' WHEN m."Token" = '26017' THEN 'vix' WHEN m."InstrumentType" = 1 THEN 'future' ELSE 'option' END AS cls, m."ExpiryDate", m."StrikePrice"
  FROM master m
  WHERE m."Token" IN ('26000', '26017') OR m."Token" IN (SELECT "Token" FROM fut)
     OR (m."Underlying" = 'NIFTY' AND m."InstrumentType" = 2 AND m."StrikePrice" IS NOT NULL AND m."ExpiryDate" = (SELECT expiry FROM wk))
), t AS MATERIALIZED (
  SELECT k."Id", k."Token", i.cls, k."ExchangeTimestamp", k."ReceivedAt", k."LastPrice", k."Volume",
         k.bid1_price, k.bid1_qty, k.bid2_price, k.bid2_qty, k.bid3_price, k.bid3_qty, k.bid4_price, k.bid4_qty, k.bid5_price, k.bid5_qty,
         k.ask1_price, k.ask1_qty, k.ask2_price, k.ask2_qty, k.ask3_price, k.ask3_qty, k.ask4_price, k.ask4_qty, k.ask5_price, k.ask5_qty
  FROM ticks k JOIN ins i ON i."Token" = k."Token"
  WHERE k."ExchangeTimestamp" >= ((:'day'::date + time '09:15') AT TIME ZONE 'Asia/Kolkata')
    AND k."ExchangeTimestamp" <  ((:'day'::date + time '15:30:01') AT TIME ZONE 'Asia/Kolkata')
), snap AS MATERIALIZED (
  SELECT cls, bid1_price,
         ROW(bid1_price,bid1_qty,ask1_price,ask1_qty) AS l1,
         ROW(bid2_price,bid2_qty,bid3_price,bid3_qty,bid4_price,bid4_qty,bid5_price,bid5_qty,ask2_price,ask2_qty,ask3_price,ask3_qty,ask4_price,ask4_qty,ask5_price,ask5_qty) AS deep,
         lag(ROW(bid1_price,bid1_qty,ask1_price,ask1_qty)) OVER w AS pl1,
         lag(ROW(bid2_price,bid2_qty,bid3_price,bid3_qty,bid4_price,bid4_qty,bid5_price,bid5_qty,ask2_price,ask2_qty,ask3_price,ask3_qty,ask4_price,ask4_qty,ask5_price,ask5_qty)) OVER w AS pdeep
  FROM t WHERE cls IN ('future','option') AND bid1_price IS NOT NULL WINDOW w AS (PARTITION BY "Token" ORDER BY "Id")
), vol AS MATERIALIZED (
  SELECT "Volume", lag("Volume") OVER (PARTITION BY "Token" ORDER BY "Id") AS pv FROM t WHERE cls='future'
), gap AS MATERIALIZED (
  SELECT "ExchangeTimestamp" - lag("ExchangeTimestamp") OVER (PARTITION BY "Token" ORDER BY "ExchangeTimestamp","Id") AS gap, "ReceivedAt" - "ExchangeTimestamp" AS lag FROM t WHERE cls='future'
), r_master AS (
  SELECT 'master' AS sec, '' AS cls, m.metric, m.val FROM (SELECT
       (SELECT count(*) FROM master) AS instruments_in_master,
       (SELECT count(*) FROM master WHERE "Underlying" = 'NIFTY' AND "InstrumentType" = 1) AS nifty_futures,
       (SELECT count(*) FROM master WHERE "Underlying" <> 'NIFTY' AND "InstrumentType" = 1) AS other_underlying_futures,
       (SELECT count(DISTINCT "Underlying") FROM master) AS underlyings,
       (SELECT "ExpiryDate" FROM master WHERE "Token" IN (SELECT "Token" FROM fut)) AS designated_future_expiry,
       (SELECT "Token" FROM fut) AS designated_future_token,
       (SELECT expiry FROM wk) AS weekly_option_expiry,
       (SELECT count(*) FROM ins WHERE cls = 'option') AS weekly_option_contracts_selected) s
  CROSS JOIN LATERAL (VALUES ('instruments_in_master', s.instruments_in_master::text), ('nifty_futures', s.nifty_futures::text), ('other_underlying_futures', s.other_underlying_futures::text), ('underlyings', s.underlyings::text),
       ('designated_future_token', s.designated_future_token), ('designated_future_expiry', s.designated_future_expiry::text), ('weekly_option_expiry', s.weekly_option_expiry::text), ('weekly_option_contracts_selected', s.weekly_option_contracts_selected::text)) m(metric, val)
), r_ins AS (
  SELECT 'instruments' AS sec, cls, m.metric, m.val FROM (SELECT cls, count(*) AS instruments, count(DISTINCT "ExpiryDate") AS expiries, min("ExpiryDate") AS first_expiry, max("ExpiryDate") AS last_expiry, count(DISTINCT "StrikePrice") AS strikes FROM ins GROUP BY cls) s
  CROSS JOIN LATERAL (VALUES ('instruments', s.instruments::text), ('expiries', s.expiries::text), ('first_expiry', s.first_expiry::text), ('last_expiry', s.last_expiry::text), ('strikes', s.strikes::text)) m(metric, val)
), r_ticks AS (
  SELECT 'ticks' AS sec, cls, m.metric, m.val FROM (SELECT cls, count(*) AS ticks, count(DISTINCT "Token") AS tokens_with_ticks, min("ExchangeTimestamp" AT TIME ZONE 'Asia/Kolkata') AS first_tick_ist, max("ExchangeTimestamp" AT TIME ZONE 'Asia/Kolkata') AS last_tick_ist,
          count(*) FILTER (WHERE "LastPrice" > 0) AS with_price, count(*) FILTER (WHERE "Volume" > 0) AS with_volume FROM t GROUP BY cls) s
  CROSS JOIN LATERAL (VALUES ('ticks', s.ticks::text), ('tokens_with_ticks', s.tokens_with_ticks::text), ('first_tick_ist', s.first_tick_ist::text), ('last_tick_ist', s.last_tick_ist::text), ('with_price', s.with_price::text), ('with_volume', s.with_volume::text)) m(metric, val)
), r_depth AS (
  SELECT 'depth' AS sec, cls, m.metric, m.val FROM (SELECT cls, count(*) FILTER (WHERE bid1_price IS NOT NULL OR ask1_price IS NOT NULL) AS rows_with_book,
       count(*) FILTER (WHERE bid1_price>0 AND bid1_qty>0 AND bid2_price>0 AND bid2_qty>0 AND bid3_price>0 AND bid3_qty>0 AND bid4_price>0 AND bid4_qty>0 AND bid5_price>0 AND bid5_qty>0
                         AND ask1_price>0 AND ask1_qty>0 AND ask2_price>0 AND ask2_qty>0 AND ask3_price>0 AND ask3_qty>0 AND ask4_price>0 AND ask4_qty>0 AND ask5_price>0 AND ask5_qty>0) AS rows_full_5_levels,
       count(*) FILTER (WHERE bid1_price IS NOT NULL AND bid2_price IS NULL) AS rows_level1_only
       FROM t WHERE cls IN ('future','option') GROUP BY cls) s
  CROSS JOIN LATERAL (VALUES ('rows_with_book', s.rows_with_book::text), ('rows_full_5_levels', s.rows_full_5_levels::text), ('rows_level1_only', s.rows_level1_only::text)) m(metric, val)
), r_changes AS (
  SELECT 'changes' AS sec, cls, m.metric, m.val FROM (SELECT cls, count(*) FILTER (WHERE pl1 IS NOT NULL AND (l1 IS DISTINCT FROM pl1 OR deep IS DISTINCT FROM pdeep)) AS distinct_snapshot_changes,
       count(*) FILTER (WHERE pl1 IS NOT NULL AND l1 IS DISTINCT FROM pl1) AS level1_changed,
       count(*) FILTER (WHERE pl1 IS NOT NULL AND deep IS DISTINCT FROM pdeep) AS levels2to5_changed FROM snap GROUP BY cls) s
  CROSS JOIN LATERAL (VALUES ('distinct_snapshot_changes', s.distinct_snapshot_changes::text), ('level1_changed', s.level1_changed::text), ('levels2to5_changed', s.levels2to5_changed::text)) m(metric, val)
), r_volume AS (
  SELECT 'volume' AS sec, 'future' AS cls, m.metric, m.val FROM (SELECT count(*) AS ticks, min("Volume") AS min_volume, max("Volume") AS max_volume, count(*) FILTER (WHERE pv IS NOT NULL AND "Volume" < pv) AS decreases FROM vol) s
  CROSS JOIN LATERAL (VALUES ('ticks', s.ticks::text), ('min_volume', s.min_volume::text), ('max_volume', s.max_volume::text), ('decreases', s.decreases::text)) m(metric, val)
), r_gaps AS (
  SELECT 'gaps' AS sec, 'future' AS cls, m.metric, m.val FROM (SELECT count(*) FILTER (WHERE gap >= interval '10 seconds') AS gaps_ge_10s, count(*) FILTER (WHERE gap >= interval '30 seconds') AS gaps_ge_30s, count(*) FILTER (WHERE gap >= interval '60 seconds') AS gaps_ge_60s,
       max(gap) AS max_gap, max(lag) AS max_receive_lag, count(*) FILTER (WHERE lag >= interval '10 seconds') AS ticks_received_10s_or_more_late FROM gap) s
  CROSS JOIN LATERAL (VALUES ('gaps_ge_10s', s.gaps_ge_10s::text), ('gaps_ge_30s', s.gaps_ge_30s::text), ('gaps_ge_60s', s.gaps_ge_60s::text), ('max_gap', s.max_gap::text), ('max_receive_lag', s.max_receive_lag::text), ('ticks_received_10s_or_more_late', s.ticks_received_10s_or_more_late::text)) m(metric, val)
), r_greek AS (
  SELECT 'greek' AS sec, '' AS cls, m.metric, m.val FROM (SELECT
       (SELECT count(*) FILTER (WHERE bid1_price>0 AND ask1_price>0 AND ask1_price>=bid1_price) FROM t WHERE cls='option') AS option_quote_rows,
       (SELECT count(DISTINCT "Token") FILTER (WHERE bid1_price>0 AND ask1_price>0) FROM t WHERE cls='option') AS option_tokens_with_quote,
       (SELECT count(*) FILTER (WHERE "LastPrice">0) FROM t WHERE cls='spot') AS spot_ticks_with_price) s
  CROSS JOIN LATERAL (VALUES ('option_quote_rows', s.option_quote_rows::text), ('option_tokens_with_quote', s.option_tokens_with_quote::text), ('spot_ticks_with_price', s.spot_ticks_with_price::text)) m(metric, val)
)
SELECT sec, cls, metric, val FROM (
  SELECT 0 AS o, * FROM r_master UNION ALL SELECT 1, * FROM r_ins UNION ALL SELECT 2, * FROM r_ticks UNION ALL SELECT 3, * FROM r_depth UNION ALL SELECT 4, * FROM r_changes
  UNION ALL SELECT 5, * FROM r_volume UNION ALL SELECT 6, * FROM r_gaps UNION ALL SELECT 7, * FROM r_greek
  UNION ALL SELECT 8, 'end', '', 'complete', '1'
) x ORDER BY o, cls, metric;
