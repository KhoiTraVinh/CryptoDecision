-- What leveraged traders are doing, kept for research. No strategy reads these tables.
--
--   perp_context      funding, open interest, mark/index price: one row a minute per venue
--   order_book_depth  resting bids and asks near the price: one snapshot every 20 s per book
--   liquidations      one row per liquidated position the venue reports
--
-- About 2.5 MB a day together, so nothing is dropped.

CREATE TABLE IF NOT EXISTS perp_context (
    symbol        VARCHAR(20)    NOT NULL,
    exchange      VARCHAR(16)    NOT NULL,
    taken_at      TIMESTAMPTZ    NOT NULL,
    funding_rate  NUMERIC(12, 8) NOT NULL,
    open_interest NUMERIC(24, 4) NOT NULL,
    mark_price    NUMERIC(20, 8),
    index_price   NUMERIC(20, 8),
    PRIMARY KEY (symbol, exchange, taken_at)
);

COMMENT ON COLUMN perp_context.funding_rate  IS 'Rate of the current funding period as a fraction (0.0001 = 0.01%); positive = longs pay shorts';
COMMENT ON COLUMN perp_context.open_interest IS 'Open contracts, in coins, one side counted';
COMMENT ON COLUMN perp_context.mark_price    IS 'NULL for OKX, which reports it on another endpoint';

CREATE TABLE IF NOT EXISTS order_book_depth (
    symbol      VARCHAR(20)    NOT NULL,
    exchange    VARCHAR(16)    NOT NULL,
    taken_at    TIMESTAMPTZ    NOT NULL,
    mid_price   NUMERIC(20, 8) NOT NULL,
    spread_bps  NUMERIC(10, 4) NOT NULL,
    bid_usd_10  NUMERIC(20, 2) NOT NULL,
    ask_usd_10  NUMERIC(20, 2) NOT NULL,
    bid_usd_50  NUMERIC(20, 2) NOT NULL,
    ask_usd_50  NUMERIC(20, 2) NOT NULL,
    bid_usd_100 NUMERIC(20, 2) NOT NULL,
    ask_usd_100 NUMERIC(20, 2) NOT NULL,
    PRIMARY KEY (symbol, exchange, taken_at)
);

COMMENT ON TABLE order_book_depth IS 'USD resting within 10, 50 and 100 basis points of the mid price (each includes the narrower ones)';

CREATE TABLE IF NOT EXISTS liquidations (
    symbol    VARCHAR(20)    NOT NULL,
    exchange  VARCHAR(16)    NOT NULL,
    liq_time  TIMESTAMPTZ    NOT NULL,
    side      VARCHAR(8)     NOT NULL CHECK (side IN ('LONG', 'SHORT')),
    price     NUMERIC(20, 8) NOT NULL,
    quantity  NUMERIC(24, 8) NOT NULL,
    usd       NUMERIC(20, 2) NOT NULL,
    PRIMARY KEY (symbol, exchange, liq_time, side, price, quantity)
);

COMMENT ON COLUMN liquidations.side     IS 'The position that was closed by force: LONG = a buyer was sold out';
COMMENT ON COLUMN liquidations.exchange IS 'BYBIT_PERP reports every one. BINANCE_PERP publishes only a sample, so never compare venue totals';
