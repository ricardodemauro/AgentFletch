CREATE TABLE af."Schedules" (
    "Id" uuid NOT NULL,
    "Owner" uuid NOT NULL,
    "ThreadId" uuid NOT NULL,
    "Agent" text NOT NULL,
    "Binding" text NOT NULL,
    "State" text NOT NULL,
    "Revision" bigint NOT NULL,
    "Version" bigint NOT NULL,
    "Generation" bigint NOT NULL,
    "Cursor" bigint NOT NULL,
    CONSTRAINT "PK_Schedules" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_Schedule" CHECK ("Version" >= "Revision" AND "Revision" > 0 AND "Generation" >= 0 AND "Generation" <= "Version" AND "State" IN ('Pending','Paused','Planning','Archived')),
    CONSTRAINT "FK_Schedules_Threads_ThreadId" FOREIGN KEY ("ThreadId") REFERENCES af."Threads" ("Id") ON DELETE RESTRICT
);


CREATE TABLE af."ScheduleRevisions" (
    "Schedule" uuid NOT NULL,
    "Number" bigint NOT NULL,
    "Effective" bigint NOT NULL,
    "Definition" bytea NOT NULL,
    CONSTRAINT "PK_ScheduleRevisions" PRIMARY KEY ("Schedule", "Number"),
    CONSTRAINT "FK_ScheduleRevisions_Schedules_Schedule" FOREIGN KEY ("Schedule") REFERENCES af."Schedules" ("Id") ON DELETE RESTRICT
);


CREATE TABLE af."Occurrences" (
    "Id" uuid NOT NULL,
    "Schedule" uuid NOT NULL,
    "Slot" text NOT NULL,
    "Revision" bigint NOT NULL,
    "State" text NOT NULL,
    "Resolved" bigint NOT NULL,
    "Intended" bigint,
    "Adjustment" text NOT NULL,
    CONSTRAINT "PK_Occurrences" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_Occurrence" CHECK ("State" IN ('Planned','Waiting','Manual','Skipped','Superseded','Admitted')),
    CONSTRAINT "FK_Occurrences_ScheduleRevisions_Schedule_Revision" FOREIGN KEY ("Schedule", "Revision") REFERENCES af."ScheduleRevisions" ("Schedule", "Number") ON DELETE RESTRICT
);


CREATE TABLE af."ScheduleChanges" (
    "Schedule" uuid NOT NULL,
    "Version" bigint NOT NULL,
    "Revision" bigint NOT NULL,
    "Operation" uuid NOT NULL,
    "AdmittedOccurrence" uuid,
    "RunId" uuid,
    "Digest" text NOT NULL,
    "TimerGeneration" bigint,
    "Recorded" bigint NOT NULL,
    "Receipt" bytea NOT NULL,
    CONSTRAINT "PK_ScheduleChanges" PRIMARY KEY ("Schedule", "Version"),
    CONSTRAINT "CK_Admission" CHECK (("AdmittedOccurrence" IS NULL) = ("RunId" IS NULL)),
    CONSTRAINT "FK_ScheduleChanges_Occurrences_AdmittedOccurrence" FOREIGN KEY ("AdmittedOccurrence") REFERENCES af."Occurrences" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_ScheduleChanges_Runs_RunId" FOREIGN KEY ("RunId") REFERENCES af."Runs" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_ScheduleChanges_ScheduleRevisions_Schedule_Revision" FOREIGN KEY ("Schedule", "Revision") REFERENCES af."ScheduleRevisions" ("Schedule", "Number") ON DELETE RESTRICT
);


CREATE INDEX "IX_Occurrences_Schedule_Revision" ON af."Occurrences" ("Schedule", "Revision");


CREATE UNIQUE INDEX "IX_Occurrences_Schedule_Slot" ON af."Occurrences" ("Schedule", "Slot");


CREATE UNIQUE INDEX "IX_Occurrences_Schedule_State" ON af."Occurrences" ("Schedule", "State") WHERE "State" IN ('Planned','Waiting');


CREATE UNIQUE INDEX "IX_ScheduleChanges_AdmittedOccurrence" ON af."ScheduleChanges" ("AdmittedOccurrence");


CREATE UNIQUE INDEX "IX_ScheduleChanges_RunId" ON af."ScheduleChanges" ("RunId");


CREATE UNIQUE INDEX "IX_ScheduleChanges_Schedule_Operation" ON af."ScheduleChanges" ("Schedule", "Operation");


CREATE INDEX "IX_ScheduleChanges_Schedule_Revision" ON af."ScheduleChanges" ("Schedule", "Revision");


CREATE UNIQUE INDEX "IX_ScheduleChanges_Schedule_TimerGeneration" ON af."ScheduleChanges" ("Schedule", "TimerGeneration");


CREATE INDEX "IX_Schedules_Owner_Id" ON af."Schedules" ("Owner", "Id");


CREATE UNIQUE INDEX "IX_Schedules_ThreadId" ON af."Schedules" ("ThreadId");
