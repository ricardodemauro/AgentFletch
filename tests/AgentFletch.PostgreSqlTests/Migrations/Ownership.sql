CREATE TABLE af."WriterBarrier" (
    "Id" integer NOT NULL,
    CONSTRAINT "PK_WriterBarrier" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_Singleton" CHECK ("Id" = 1)
);


CREATE TABLE af."TaskRoots" (
    "Root" uuid NOT NULL,
    "Factory" boolean NOT NULL,
    "Paused" boolean NOT NULL,
    "WakeCompletion" boolean NOT NULL,
    "WakeClarification" boolean NOT NULL,
    "Policy" text NOT NULL,
    "Version" bigint NOT NULL,
    "ChangeSequence" bigint NOT NULL,
    "NextPosition" bigint NOT NULL,
    "NextCreation" bigint NOT NULL,
    "NextAdmission" bigint NOT NULL,
    CONSTRAINT "PK_TaskRoots" PRIMARY KEY ("Root"),
    CONSTRAINT "CK_Root" CHECK ("Version" >= 0 AND "ChangeSequence" >= "Version" AND "NextPosition" >= 0 AND "NextCreation" >= 0 AND "NextAdmission" >= 0),
    CONSTRAINT "FK_TaskRoots_Threads_Root" FOREIGN KEY ("Root") REFERENCES af."Threads" ("Id") ON DELETE RESTRICT
);


CREATE TABLE af."TaskCommits" (
    "Operation" uuid NOT NULL,
    "Root" uuid NOT NULL,
    "ChangeSequence" bigint NOT NULL,
    "Version" bigint NOT NULL,
    "Kind" text NOT NULL,
    "Digest" text NOT NULL,
    "Run" uuid,
    "Revision" bigint,
    "ObservationDigest" text,
    CONSTRAINT "PK_TaskCommits" PRIMARY KEY ("Operation"),
    CONSTRAINT "CK_Stamp" CHECK ("Version" >= 0 AND "ChangeSequence" >= "Version" AND ("Kind" IN ('Recover','ClearEffectHold')) = ("ObservationDigest" IS NOT NULL)),
    CONSTRAINT "FK_TaskCommits_TaskRoots_Root" FOREIGN KEY ("Root") REFERENCES af."TaskRoots" ("Root") ON DELETE RESTRICT
);


CREATE TABLE af."TaskMembers" (
    "Thread" uuid NOT NULL,
    "Root" uuid NOT NULL,
    CONSTRAINT "PK_TaskMembers" PRIMARY KEY ("Thread"),
    CONSTRAINT "AK_TaskMembers_Root_Thread" UNIQUE ("Root", "Thread"),
    CONSTRAINT "FK_TaskMembers_TaskRoots_Root" FOREIGN KEY ("Root") REFERENCES af."TaskRoots" ("Root") ON DELETE RESTRICT,
    CONSTRAINT "FK_TaskMembers_Threads_Thread" FOREIGN KEY ("Thread") REFERENCES af."Threads" ("Id") ON DELETE RESTRICT
);


CREATE TABLE af."TaskRuns" (
    "Run" uuid NOT NULL,
    "Root" uuid NOT NULL,
    "Thread" uuid NOT NULL,
    "Episode" uuid NOT NULL,
    "OwnerNonce" uuid NOT NULL,
    "StopRequested" boolean NOT NULL,
    "AtQueueCap" boolean NOT NULL,
    "EffectHold" boolean NOT NULL,
    "RecoveryOperation" uuid,
    CONSTRAINT "PK_TaskRuns" PRIMARY KEY ("Run"),
    CONSTRAINT "FK_TaskRuns_Runs_Thread_Run" FOREIGN KEY ("Thread", "Run") REFERENCES af."Runs" ("ThreadId", "Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_TaskRuns_TaskMembers_Root_Thread" FOREIGN KEY ("Root", "Thread") REFERENCES af."TaskMembers" ("Root", "Thread") ON DELETE RESTRICT
);


INSERT INTO af."WriterBarrier" ("Id")
VALUES (1);


CREATE UNIQUE INDEX "IX_TaskCommits_Root_ChangeSequence" ON af."TaskCommits" ("Root", "ChangeSequence");


CREATE UNIQUE INDEX "IX_TaskCommits_Root_Run" ON af."TaskCommits" ("Root", "Run") WHERE "Kind" = 'ClearEffectHold';


CREATE UNIQUE INDEX "IX_TaskRuns_RecoveryOperation" ON af."TaskRuns" ("RecoveryOperation");


CREATE INDEX "IX_TaskRuns_Root_EffectHold" ON af."TaskRuns" ("Root", "EffectHold");


CREATE INDEX "IX_TaskRuns_Root_Thread" ON af."TaskRuns" ("Root", "Thread");


CREATE INDEX "IX_TaskRuns_Thread_Run" ON af."TaskRuns" ("Thread", "Run");
