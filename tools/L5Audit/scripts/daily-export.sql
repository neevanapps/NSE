-- DRAFT, NOT YET RUN. Smallest daily research export (adaptive tables + receive gaps). Read-only; run by hand after the session close with the same
-- read-only PGOPTIONS as Export-L5.ps1, from an empty output folder:  psql ... -v day=2026-12-01 -f daily-export.sql
\set ON_ERROR_STOP on
\connect niftysignal_adaptive_observer

COPY (SELECT * FROM adaptive_sessions WHERE "TradeDate" = :'day' AND "ModelVersion" = 'adaptive-fixed13650-v1') TO STDOUT WITH CSV HEADER \g adaptive_sessions.csv
COPY (SELECT x.* FROM adaptive_future_bars x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day' ORDER BY x."SessionId",x."BarSeq") TO STDOUT WITH CSV HEADER \g adaptive_future_bars.csv
COPY (SELECT x.* FROM adaptive_bar_close_atm x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day' ORDER BY x."SessionId",x."BarSeq") TO STDOUT WITH CSV HEADER \g adaptive_bar_close_atm.csv
COPY (SELECT x.* FROM adaptive_futures_depth5_bars x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day' ORDER BY x."SessionId",x."BarSeq") TO STDOUT WITH CSV HEADER \g adaptive_futures_depth5_bars.csv
COPY (SELECT x.* FROM adaptive_options_depth5_bars x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day' ORDER BY x."SessionId",x."BarSeq",x."Token") TO STDOUT WITH CSV HEADER \g adaptive_options_depth5_bars.csv
COPY (SELECT x.* FROM adaptive_options_depth5_attestation x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day' ORDER BY x."SessionId",x."BarSeq") TO STDOUT WITH CSV HEADER \g adaptive_options_depth5_attestation.csv
COPY (SELECT x.* FROM adaptive_projection_health x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day') TO STDOUT WITH CSV HEADER \g adaptive_projection_health.csv
COPY (SELECT x.* FROM adaptive_option_strike_bars x JOIN adaptive_sessions s ON s."Id"=x."SessionId" WHERE s."TradeDate" = :'day' ORDER BY x."SessionId",x."BarSeq",x."Token") TO STDOUT WITH CSV HEADER \g adaptive_option_strike_bars.csv

\connect niftysignal
-- Receive gaps over 5 s, 09:15-15:30 IST, for the future and the spot index of the day (uses the (Token, ExchangeTimestamp) index).
COPY (
  WITH t AS (
    SELECT k."Token", k."ReceivedAt", lag(k."ReceivedAt") OVER (PARTITION BY k."Token" ORDER BY k."ReceivedAt") AS previous
    FROM ticks k
    WHERE k."Token" IN (SELECT "Token" FROM instruments WHERE "AsOfDate" = :'day' AND "OptionType" IS NULL)
      AND k."ExchangeTimestamp" >= ((:'day')::date + time '09:15') AT TIME ZONE 'Asia/Kolkata'
      AND k."ExchangeTimestamp" <  ((:'day')::date + time '15:30') AT TIME ZONE 'Asia/Kolkata')
  SELECT "Token", previous AS gap_from, "ReceivedAt" AS gap_to, extract(epoch FROM "ReceivedAt" - previous) AS gap_seconds
  FROM t WHERE "ReceivedAt" - previous > interval '5 seconds' ORDER BY "Token", gap_from
) TO STDOUT WITH CSV HEADER \g receive_gaps.csv
