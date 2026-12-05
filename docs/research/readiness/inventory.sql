-- Physically available trading dates: dates in the instrument master with a row count only (metadata; no tick content, no values). Read-only.
SET default_transaction_read_only = on;
SELECT "AsOfDate", count(*) AS instruments, count(*) FILTER (WHERE "InstrumentType"=1) AS futures FROM instruments GROUP BY "AsOfDate" ORDER BY 1;
