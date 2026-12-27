-- Record the surges the perp/spot filter refuses, so the filter itself can be measured.
--
--   perp_spot_ratio  Binance perp over Binance spot volume (15 min) when the trigger fired
--   refused_by       the filter that refused it (PERP_LED, NO_PERP_DATA); NULL = the rule
--                    allowed it, which is what every existing row is
--
-- Both are nullable with no default, so the bot still running the previous image during a
-- deploy is unaffected.

ALTER TABLE signal_outcomes
    ADD COLUMN IF NOT EXISTS perp_spot_ratio NUMERIC(12,4),
    ADD COLUMN IF NOT EXISTS refused_by      TEXT;

COMMENT ON COLUMN signal_outcomes.refused_by IS
    'Filter that refused the signal; NULL = allowed by the rule. Filter on it before drawing '
    'statistics: refused rows were never tradeable.';
