DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'af') THEN
        CREATE SCHEMA af;
    END IF;
END $EF$;


CREATE TABLE af."Threads" (
    "Id" uuid NOT NULL,
    "AgentId" text NOT NULL,
    "RootId" text,
    "CreatedUtc" bigint NOT NULL,
    "UpdatedUtc" bigint NOT NULL,
    "Revision" bigint NOT NULL,
    "ActiveRunId" uuid,
    CONSTRAINT "PK_Threads" PRIMARY KEY ("Id")
);


CREATE TABLE af."QueuedInputs" (
    "ThreadId" uuid NOT NULL,
    "Position" bigint NOT NULL,
    "Kind" integer NOT NULL,
    "Text" bytea NOT NULL,
    "CommandId" text,
    "State" text NOT NULL,
    CONSTRAINT "PK_QueuedInputs" PRIMARY KEY ("ThreadId", "Position"),
    CONSTRAINT "CK_Input_Kind" CHECK ("Kind" IN (0,1)),
    CONSTRAINT "CK_Input_Position" CHECK ("Position" >= 0),
    CONSTRAINT "CK_Input_State" CHECK ("State" IN ('Pending','Claimed','Cleared')),
    CONSTRAINT "FK_QueuedInputs_Threads_ThreadId" FOREIGN KEY ("ThreadId") REFERENCES af."Threads" ("Id") ON DELETE CASCADE
);


CREATE TABLE af."Handoffs" (
    "ThreadId" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "CallId" text NOT NULL,
    "FromId" text NOT NULL,
    "ToId" text NOT NULL,
    "IsReturn" boolean NOT NULL,
    "Ordinals" text NOT NULL,
    "RemainingSwitches" integer NOT NULL,
    "RemainingQueuedRuns" integer NOT NULL,
    CONSTRAINT "PK_Handoffs" PRIMARY KEY ("ThreadId", "RunId")
);


CREATE TABLE af."Runs" (
    "Id" uuid NOT NULL,
    "ThreadId" uuid NOT NULL,
    "Position" bigint NOT NULL,
    "ContinuationOf" uuid,
    "Input" bytea NOT NULL,
    "Status" integer NOT NULL,
    "ModelCalls" integer NOT NULL,
    "ToolCalls" integer NOT NULL,
    "Failure" integer,
    "Revision" bigint NOT NULL,
    "StartedUtc" bigint NOT NULL,
    "EndedUtc" bigint,
    CONSTRAINT "PK_Runs" PRIMARY KEY ("Id"),
    CONSTRAINT "AK_Runs_ThreadId_Id" UNIQUE ("ThreadId", "Id"),
    CONSTRAINT "FK_Runs_Handoffs_ThreadId_ContinuationOf" FOREIGN KEY ("ThreadId", "ContinuationOf") REFERENCES af."Handoffs" ("ThreadId", "RunId"),
    CONSTRAINT "FK_Runs_Threads_ThreadId" FOREIGN KEY ("ThreadId") REFERENCES af."Threads" ("Id") ON DELETE CASCADE
);


CREATE TABLE af."Messages" (
    "ThreadId" uuid NOT NULL,
    "Ordinal" bigint NOT NULL,
    "RunId" uuid NOT NULL,
    "CreatedUtc" bigint NOT NULL,
    "Role" integer NOT NULL,
    "Content" bytea NOT NULL,
    CONSTRAINT "PK_Messages" PRIMARY KEY ("ThreadId", "Ordinal"),
    CONSTRAINT "FK_Messages_Runs_ThreadId_RunId" FOREIGN KEY ("ThreadId", "RunId") REFERENCES af."Runs" ("ThreadId", "Id") ON DELETE CASCADE
);


CREATE TABLE af."ToolInvocations" (
    "RunId" uuid NOT NULL,
    "CallId" text NOT NULL,
    "Position" integer NOT NULL,
    "Name" text NOT NULL,
    "Arguments" bytea NOT NULL,
    "Status" integer NOT NULL,
    "RequestedUtc" bigint NOT NULL,
    "StartedUtc" bigint,
    "EndedUtc" bigint,
    "Result" bytea,
    CONSTRAINT "PK_ToolInvocations" PRIMARY KEY ("RunId", "CallId"),
    CONSTRAINT "FK_ToolInvocations_Runs_RunId" FOREIGN KEY ("RunId") REFERENCES af."Runs" ("Id") ON DELETE CASCADE
);


CREATE INDEX "IX_Handoffs_RunId_CallId" ON af."Handoffs" ("RunId", "CallId");


CREATE INDEX "IX_Messages_ThreadId_RunId" ON af."Messages" ("ThreadId", "RunId");


CREATE UNIQUE INDEX "IX_Runs_ContinuationOf" ON af."Runs" ("ContinuationOf");


CREATE UNIQUE INDEX "IX_Runs_ThreadId" ON af."Runs" ("ThreadId") WHERE "Status" = 1;


CREATE INDEX "IX_Runs_ThreadId_ContinuationOf" ON af."Runs" ("ThreadId", "ContinuationOf");


CREATE UNIQUE INDEX "IX_Runs_ThreadId_Position" ON af."Runs" ("ThreadId", "Position");


CREATE UNIQUE INDEX "IX_ToolInvocations_RunId_Position" ON af."ToolInvocations" ("RunId", "Position");


ALTER TABLE af."Handoffs" ADD CONSTRAINT "FK_Handoffs_Runs_ThreadId_RunId" FOREIGN KEY ("ThreadId", "RunId") REFERENCES af."Runs" ("ThreadId", "Id") ON DELETE CASCADE;


ALTER TABLE af."Handoffs" ADD CONSTRAINT "FK_Handoffs_ToolInvocations_RunId_CallId" FOREIGN KEY ("RunId", "CallId") REFERENCES af."ToolInvocations" ("RunId", "CallId") ON DELETE CASCADE;
