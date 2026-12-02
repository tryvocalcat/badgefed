-- Fix: BadgeRecord.BadgeId had a foreign key that referenced a non-existent table
-- ("BadgeId") instead of the "Badge" table. On SQLite builds where foreign key enforcement
-- is enabled, this made every INSERT into BadgeRecord fail at prepare time with:
--   "SQL logic error: no such table: main.BadgeId"
--
-- The BadgeId column also uses 0 as a sentinel for external badges, which have no matching
-- Badge row, so a real foreign key could never be satisfied for those records. We therefore
-- rebuild the table without the foreign key constraint.
--
-- The migration runner disables foreign key enforcement while a migration runs, so the
-- drop/recreate below is safe.

CREATE TABLE BadgeRecord_new (
    Id INTEGER PRIMARY KEY,
    Title TEXT NOT NULL CHECK(length(Title) >= 2 AND length(Title) <= 100),
    IssuedBy TEXT NOT NULL,
    Description TEXT CHECK(length(Description) <= 500),
    Image TEXT,
    ImageAltText TEXT CHECK(length(ImageAltText) <= 1500),
    EarningCriteria TEXT CHECK(length(EarningCriteria) <= 500),
    Hashtags TEXT,
    IssuedOn DATETIME NOT NULL,
    IssuedToEmail TEXT NOT NULL,
    IssuedToName TEXT NOT NULL,
    IssuedToSubjectUri TEXT NOT NULL,
    AcceptedOn DATETIME,
    LastUpdated DATETIME DEFAULT CURRENT_TIMESTAMP,
    FingerPrint TEXT NULL,
    AcceptKey TEXT NULL,
    BadgeId INTEGER NULL DEFAULT 0,
    IsExternal BOOLEAN DEFAULT FALSE,
    Visibility TEXT NOT NULL CHECK(Visibility IN ('Public', 'Private', 'Unlisted')) DEFAULT 'Public',
    NotifiedOfGrant BOOLEAN DEFAULT FALSE,
    NoteId TEXT NULL,
    BoostedOn DATETIME NULL,
    RevokedAt DATETIME NULL,
    RevocationReason TEXT NULL
);

INSERT INTO BadgeRecord_new (
    Id, Title, IssuedBy, Description, Image, ImageAltText, EarningCriteria, Hashtags,
    IssuedOn, IssuedToEmail, IssuedToName, IssuedToSubjectUri, AcceptedOn, LastUpdated,
    FingerPrint, AcceptKey, BadgeId, IsExternal, Visibility, NotifiedOfGrant, NoteId,
    BoostedOn, RevokedAt, RevocationReason
)
SELECT
    Id, Title, IssuedBy, Description, Image, ImageAltText, EarningCriteria, Hashtags,
    IssuedOn, IssuedToEmail, IssuedToName, IssuedToSubjectUri, AcceptedOn, LastUpdated,
    FingerPrint, AcceptKey, BadgeId, IsExternal, Visibility, NotifiedOfGrant, NoteId,
    BoostedOn, RevokedAt, RevocationReason
FROM BadgeRecord;

DROP TABLE BadgeRecord;

ALTER TABLE BadgeRecord_new RENAME TO BadgeRecord;

CREATE TRIGGER UpdateBadgeRecordTimestamp
AFTER UPDATE ON BadgeRecord
FOR EACH ROW
BEGIN
    UPDATE BadgeRecord SET LastUpdated = CURRENT_TIMESTAMP WHERE Id = OLD.Id;
END;

CREATE INDEX IX_BadgeRecord_BoostedOn ON BadgeRecord(BoostedOn);
