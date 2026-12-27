CREATE TABLE IF NOT EXISTS reports (
  id TEXT NOT NULL, part INTEGER NOT NULL CHECK(part IN (1,2)),
  received INTEGER NOT NULL DEFAULT (unixepoch()), payload TEXT NOT NULL,
  PRIMARY KEY (id,part)
);
CREATE INDEX IF NOT EXISTS report_age ON reports(received);
