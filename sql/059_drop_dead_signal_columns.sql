-- Drop columns nothing writes or reads any more: the z-score/venue-vote fields of the
-- retired scorer, the LLM gate's columns and its report view, and bot_trades' composite
-- score. bot_trades_archive keeps its copies. Every statement is IF EXISTS.

DROP VIEW IF EXISTS signal_gate_report;
DROP FUNCTION IF EXISTS gate_premise_contradicted(text, smallint, bigint);
DROP FUNCTION IF EXISTS gate_reason_cluster(text);

ALTER TABLE signal_outcomes
    DROP COLUMN IF EXISTS aggregate_z,
    DROP COLUMN IF EXISTS agreeing_venues,
    DROP COLUMN IF EXISTS excluded_venues,
    DROP COLUMN IF EXISTS dispersion_bps,
    DROP COLUMN IF EXISTS venue_votes,
    DROP COLUMN IF EXISTS gate_decision,
    DROP COLUMN IF EXISTS gate_reason,
    DROP COLUMN IF EXISTS gate_model,
    DROP COLUMN IF EXISTS gate_latency_ms;

ALTER TABLE strategy_verdicts
    DROP COLUMN IF EXISTS aggregate_z,
    DROP COLUMN IF EXISTS agree;

ALTER TABLE bot_trades
    DROP COLUMN IF EXISTS entry_composite,
    DROP COLUMN IF EXISTS gate_verdict,
    DROP COLUMN IF EXISTS gate_reason;
