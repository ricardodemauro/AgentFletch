CREATE TABLE af."OwnerJournal" (
    "Sequence" bigint NOT NULL,
    "Installation" uuid NOT NULL,
    "Nonce" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Inspection" boolean NOT NULL,
    CONSTRAINT "PK_OwnerJournal" PRIMARY KEY ("Sequence"),
    CONSTRAINT "CK_Sequence" CHECK ("Sequence" > 0)
);


CREATE UNIQUE INDEX "IX_OwnerJournal_Nonce" ON af."OwnerJournal" ("Nonce");
