-- Drop schema that nothing reads since HV became the only strategy (commit 2fb7aa8 and the
-- one that adds this file).
--
--   bot_config.use_dynamic_tp_sl        dynamic TP/SL widening, removed (was off)
--   bot_config.suspend_on_high_volume   HV_REGIME suspension of other strategies, removed
--   bot_config.max_open_total           account-wide cap, inert with one strategy, removed
--   bot_config.position_pct             percentage-of-capital sizing fallback, removed
--   bot_trades.peak_price               fed only the dynamic widening and the ratchet
--   bot_trades.dynamic_stop_price       written by the dynamic widening only
--   bot_trades.dynamic_target_price     written by the dynamic widening only
--   daily_feature_table                 fed only the percentage-of-capital fallback
--
-- bot_trades_archive keeps its own copies of the trade columns and is left alone.
-- Every statement is IF EXISTS, so this is safe on a database that never had them.

ALTER TABLE bot_config
    DROP COLUMN IF EXISTS use_dynamic_tp_sl,
    DROP COLUMN IF EXISTS suspend_on_high_volume,
    DROP COLUMN IF EXISTS max_open_total,
    DROP COLUMN IF EXISTS position_pct;

ALTER TABLE bot_trades
    DROP COLUMN IF EXISTS peak_price,
    DROP COLUMN IF EXISTS dynamic_stop_price,
    DROP COLUMN IF EXISTS dynamic_target_price;

DROP TABLE IF EXISTS daily_feature_table;
