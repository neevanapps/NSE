-- Read-only Level-5 audit extraction. Run through Export-L5.ps1 (it forces read-only transactions).
-- Writes CSV files into the current directory. No credentials, tokens of authentication or settings are selected.
\set ON_ERROR_STOP on

\connect niftysignal_adaptive_observer
SELECT 'read_only=' || current_setting('transaction_read_only') AS check;

-- 1. Session-level availability: every adaptive session (counts only)
\copy (SELECT s."Id",s."TradeDate",s."SourceBranch",s."SourceCommitSha",s."BuildUtc",s."IsHistoricalSeed",(SELECT count(*) FROM adaptive_future_bars b WHERE b."SessionId"=s."Id") AS future_bars FROM adaptive_sessions s ORDER BY s."TradeDate",s."Id") TO 'manifest_sessions.csv' CSV HEADER
\copy (SELECT s."TradeDate",d."SessionId",d."MetricsVersion",count(*) AS rows,count(*) FILTER (WHERE d."ValidDepthEvents">0) AS depth_bars,count(*) FILTER (WHERE d."ValidMicroDev5Events">0) AS microdev_bars,count(*) FILTER (WHERE d."Ofi5" IS NOT NULL) AS ofi_bars FROM adaptive_futures_depth5_bars d JOIN adaptive_sessions s ON s."Id"=d."SessionId" GROUP BY 1,2,3 ORDER BY 1,2,3) TO 'manifest_futures_depth5.csv' CSV HEADER
\copy (SELECT s."TradeDate",d."SessionId",d."MetricsVersion",count(*) AS rows,count(DISTINCT d."BarSeq") AS bars,count(DISTINCT d."Token") AS tokens,count(*) FILTER (WHERE d."ValidDepthEvents">0) AS depth_rows,count(*) FILTER (WHERE d."ValidMicroDev5Events">0) AS microdev_rows,count(*) FILTER (WHERE d."Ofi5" IS NOT NULL) AS ofi_rows FROM adaptive_options_depth5_bars d JOIN adaptive_sessions s ON s."Id"=d."SessionId" GROUP BY 1,2,3 ORDER BY 1,2,3) TO 'manifest_options_depth5.csv' CSV HEADER
\copy (SELECT s."TradeDate",a."SessionId",a."MetricsVersion",count(*) AS attested_bars,sum(a."TokenCount") AS attested_token_rows FROM adaptive_options_depth5_attestation a JOIN adaptive_sessions s ON s."Id"=a."SessionId" GROUP BY 1,2,3 ORDER BY 1,2,3) TO 'manifest_options_attestation.csv' CSV HEADER

-- 2. Per-bar rows for 30 November and 1 December only
\copy (SELECT * FROM adaptive_sessions WHERE "TradeDate" IN ('2026-11-30','2026-12-01') ORDER BY "TradeDate","Id") TO 'adaptive_sessions.csv' CSV HEADER
\copy (SELECT b.* FROM adaptive_future_bars b JOIN adaptive_sessions s ON s."Id"=b."SessionId" WHERE s."TradeDate" IN ('2026-11-30','2026-12-01') ORDER BY b."SessionId",b."BarSeq") TO 'adaptive_future_bars.csv' CSV HEADER
\copy (SELECT b.* FROM adaptive_bar_close_atm b JOIN adaptive_sessions s ON s."Id"=b."SessionId" WHERE s."TradeDate" IN ('2026-11-30','2026-12-01') ORDER BY b."SessionId",b."BarSeq") TO 'adaptive_bar_close_atm.csv' CSV HEADER
\copy (SELECT b.* FROM adaptive_futures_depth5_bars b JOIN adaptive_sessions s ON s."Id"=b."SessionId" WHERE s."TradeDate" IN ('2026-11-30','2026-12-01') ORDER BY b."SessionId",b."BarSeq",b."MetricsVersion") TO 'adaptive_futures_depth5_bars.csv' CSV HEADER
\copy (SELECT b.* FROM adaptive_options_depth5_bars b JOIN adaptive_sessions s ON s."Id"=b."SessionId" WHERE s."TradeDate" IN ('2026-11-30','2026-12-01') ORDER BY b."SessionId",b."BarSeq",b."Token",b."MetricsVersion") TO 'adaptive_options_depth5_bars.csv' CSV HEADER
\copy (SELECT b.* FROM adaptive_options_depth5_attestation b JOIN adaptive_sessions s ON s."Id"=b."SessionId" WHERE s."TradeDate" IN ('2026-11-30','2026-12-01') ORDER BY b."SessionId",b."BarSeq") TO 'adaptive_options_depth5_attestation.csv' CSV HEADER
\copy (SELECT b.* FROM adaptive_projection_health b JOIN adaptive_sessions s ON s."Id"=b."SessionId" WHERE s."TradeDate" IN ('2026-11-30','2026-12-01')) TO 'adaptive_projection_health.csv' CSV HEADER

-- 3. Storage size of the depth sidecars (for overhead figures)
\copy (SELECT current_database() AS db,c.relname,c.reltuples::bigint AS estimated_rows,pg_total_relation_size(c.oid) AS total_bytes FROM pg_class c WHERE c.relkind='r' AND c.relname LIKE 'adaptive%') TO 'size_adaptive.csv' CSV HEADER

\connect niftysignal
SELECT 'read_only=' || current_setting('transaction_read_only') AS check;
\copy (SELECT current_database() AS db,c.relname,c.reltuples::bigint AS estimated_rows,pg_total_relation_size(c.oid) AS total_bytes,pg_database_size(current_database()) AS database_bytes FROM pg_class c WHERE c.relkind='r' AND c.relname IN ('ticks','instruments')) TO 'size_ticks.csv' CSV HEADER
\copy (SELECT * FROM instruments WHERE "AsOfDate" IN ('2026-11-30','2026-12-01') ORDER BY "AsOfDate","Token") TO 'instruments.csv' CSV HEADER

-- 4. Raw five-level rows, 09:14 to 15:35 IST, that day's instruments only (uses the (Token, ExchangeTimestamp) index)
\copy (SELECT t."Id",t."Token",t."ExchangeTimestamp",t."ReceivedAt",t.bid1_price,t.bid1_qty,t.bid2_price,t.bid2_qty,t.bid3_price,t.bid3_qty,t.bid4_price,t.bid4_qty,t.bid5_price,t.bid5_qty,t.ask1_price,t.ask1_qty,t.ask2_price,t.ask2_qty,t.ask3_price,t.ask3_qty,t.ask4_price,t.ask4_qty,t.ask5_price,t.ask5_qty FROM ticks t WHERE t."Token" IN (SELECT "Token" FROM instruments WHERE "AsOfDate"='2026-11-30') AND t."ExchangeTimestamp" >= '2026-11-30 03:44:00+00' AND t."ExchangeTimestamp" < '2026-11-30 10:05:00+00' AND t."ReceivedAt" >= '2026-11-30 03:44:00+00' ORDER BY t."Id") TO 'depth_ticks_2026-11-30.csv' CSV HEADER
\copy (SELECT t."Id",t."Token",t."ExchangeTimestamp",t."ReceivedAt",t.bid1_price,t.bid1_qty,t.bid2_price,t.bid2_qty,t.bid3_price,t.bid3_qty,t.bid4_price,t.bid4_qty,t.bid5_price,t.bid5_qty,t.ask1_price,t.ask1_qty,t.ask2_price,t.ask2_qty,t.ask3_price,t.ask3_qty,t.ask4_price,t.ask4_qty,t.ask5_price,t.ask5_qty FROM ticks t WHERE t."Token" IN (SELECT "Token" FROM instruments WHERE "AsOfDate"='2026-12-01') AND t."ExchangeTimestamp" >= '2026-12-01 03:44:00+00' AND t."ExchangeTimestamp" < '2026-12-01 10:05:00+00' AND t."ReceivedAt" >= '2026-12-01 03:44:00+00' ORDER BY t."Id") TO 'depth_ticks_2026-12-01.csv' CSV HEADER
