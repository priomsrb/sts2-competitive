-- Names no longer have to be unique (25 December 2026). SQLite can't drop a UNIQUE column, so the table is made again.
CREATE TABLE players_new (
  account TEXT PRIMARY KEY,          -- the public key
  fingerprint TEXT NOT NULL,
  name TEXT NOT NULL
);
INSERT INTO players_new (account, fingerprint, name) SELECT account, fingerprint, name FROM players;
DROP TABLE players;
ALTER TABLE players_new RENAME TO players;
CREATE INDEX players_fingerprint ON players (fingerprint);
