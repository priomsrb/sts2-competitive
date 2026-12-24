CREATE TABLE players (
  account TEXT PRIMARY KEY,          -- the public key
  fingerprint TEXT NOT NULL,
  name TEXT NOT NULL,
  name_key TEXT NOT NULL UNIQUE      -- lower case: names are unique ignoring it
);
CREATE INDEX players_fingerprint ON players (fingerprint);

CREATE TABLE runs (
  n INTEGER PRIMARY KEY,             -- the order they were registered in
  run TEXT NOT NULL UNIQUE,
  account TEXT NOT NULL,
  fingerprint TEXT NOT NULL,
  nonce TEXT NOT NULL UNIQUE,
  rules INTEGER NOT NULL,
  version TEXT NOT NULL,
  settings TEXT,                     -- JSON; none for runs from before clients sent them
  registered_at REAL NOT NULL,
  -- once it is finished:
  result TEXT,                       -- win or loss, as claimed
  abandoned INTEGER NOT NULL DEFAULT 0,
  seeds INTEGER,
  finished_at REAL,
  -- once the verifier has something to say:
  status TEXT,
  verdict TEXT,                      -- all of it, JSON
  warnings TEXT,                     -- JSON
  proven TEXT                        -- the settings it proved, JSON
);
-- An account has one run in progress at most.
CREATE UNIQUE INDEX runs_active ON runs (account) WHERE result IS NULL;
CREATE INDEX runs_fingerprint ON runs (fingerprint);
CREATE INDEX runs_unchecked ON runs (finished_at) WHERE result IS NOT NULL AND (status IS NULL OR status = 'verifying');
