-- The MAX_DRAWDOWN breaker measured the worst peak-to-trough drop over the last 500 trades,
-- so once tripped it tripped again on every cycle after a manual re-enable: a disabled bot
-- cannot trade its way back out. It now measures the CURRENT drawdown from the peak, counted
-- only over trades closed after drawdown_since. A trip stamps drawdown_since = NOW(), so
-- re-enabling starts a fresh window: re-arming the bot is accepting the loss it stopped on.
--
-- NULL = count every trade (the old window). Nullable, so the bot still running the previous
-- image during a deploy is unaffected.

ALTER TABLE bot_config
    ADD COLUMN IF NOT EXISTS drawdown_since TIMESTAMPTZ;
