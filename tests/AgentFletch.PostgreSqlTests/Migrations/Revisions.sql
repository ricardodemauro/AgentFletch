CREATE TABLE af."AgentRevisions" (
    "Id" uuid NOT NULL,
    "Revision" bigint NOT NULL,
    "Binding" text NOT NULL,
    "Name" text NOT NULL,
    "Instructions" text NOT NULL,
    "ProfileId" text NOT NULL,
    "Selection" text,
    "Archived" boolean NOT NULL,
    CONSTRAINT "PK_AgentRevisions" PRIMARY KEY ("Id", "Revision")
);


CREATE UNIQUE INDEX "IX_AgentRevisions_Binding" ON af."AgentRevisions" ("Binding");
