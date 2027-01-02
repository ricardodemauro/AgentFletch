CREATE TABLE af."Answers" (
    "Question" uuid NOT NULL,
    "Task" uuid NOT NULL,
    "QuestionDelivery" uuid NOT NULL,
    "ParentRun" uuid NOT NULL,
    "AnswerDelivery" uuid NOT NULL,
    "CallId" text NOT NULL,
    CONSTRAINT "PK_Answers" PRIMARY KEY ("Question")
);


CREATE TABLE af."Deliveries" (
    "Delivery" uuid NOT NULL,
    "Root" uuid NOT NULL,
    "Task" uuid NOT NULL,
    "Destination" uuid NOT NULL,
    "Position" bigint NOT NULL,
    "Kind" integer NOT NULL,
    "Question" uuid,
    "Text" bytea,
    "State" text NOT NULL,
    "Requested" boolean NOT NULL,
    CONSTRAINT "PK_Deliveries" PRIMARY KEY ("Delivery"),
    CONSTRAINT "AK_Deliveries_Destination_Delivery" UNIQUE ("Destination", "Delivery"),
    CONSTRAINT "CK_Delivery" CHECK ("Kind" BETWEEN 0 AND 4 AND "Position" >= 0 AND "State" IN ('Pending','Consumed','Retired') AND (NOT "Requested" OR "State" = 'Pending') AND ("Kind" IN (2,3)) = ("Question" IS NOT NULL) AND ("Kind" IN (2,3)) = ("Text" IS NOT NULL)),
    CONSTRAINT "FK_Deliveries_TaskMembers_Root_Destination" FOREIGN KEY ("Root", "Destination") REFERENCES af."TaskMembers" ("Root", "Thread") ON DELETE RESTRICT
);


CREATE TABLE af."FrozenPairs" (
    "Task" uuid NOT NULL,
    "PairPosition" bigint NOT NULL,
    "UserOrdinal" bigint NOT NULL,
    "UserMessage" bytea NOT NULL,
    "FinalMessage" bytea NOT NULL,
    CONSTRAINT "PK_FrozenPairs" PRIMARY KEY ("Task", "PairPosition"),
    CONSTRAINT "CK_Pair" CHECK ("PairPosition" >= 0 AND "UserOrdinal" >= 0)
);


CREATE TABLE af."Receipts" (
    "Delivery" uuid NOT NULL,
    "Destination" uuid NOT NULL,
    "Run" uuid NOT NULL,
    "Root" uuid NOT NULL,
    "Admission" bigint NOT NULL,
    "Authorized" boolean NOT NULL,
    CONSTRAINT "PK_Receipts" PRIMARY KEY ("Delivery"),
    CONSTRAINT "CK_Receipt" CHECK ("Admission" >= 0),
    CONSTRAINT "FK_Receipts_Deliveries_Destination_Delivery" FOREIGN KEY ("Destination", "Delivery") REFERENCES af."Deliveries" ("Destination", "Delivery") ON DELETE RESTRICT,
    CONSTRAINT "FK_Receipts_Runs_Destination_Run" FOREIGN KEY ("Destination", "Run") REFERENCES af."Runs" ("ThreadId", "Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_Receipts_TaskRoots_Root" FOREIGN KEY ("Root") REFERENCES af."TaskRoots" ("Root") ON DELETE RESTRICT,
    CONSTRAINT "FK_Receipts_TaskRuns_Run" FOREIGN KEY ("Run") REFERENCES af."TaskRuns" ("Run") ON DELETE RESTRICT
);


CREATE TABLE af."Tasks" (
    "Task" uuid NOT NULL,
    "Root" uuid NOT NULL,
    "ParentThread" uuid NOT NULL,
    "ParentRun" uuid NOT NULL,
    "ChildThread" uuid NOT NULL,
    "Episode" uuid NOT NULL,
    "ParentTask" uuid,
    "Creation" bigint NOT NULL,
    "Mode" integer NOT NULL,
    "CallId" text NOT NULL,
    "TargetId" text NOT NULL,
    "Objective" bytea NOT NULL,
    "RelevantContext" bytea NOT NULL,
    "PriorDecisions" bytea NOT NULL,
    "Constraints" bytea NOT NULL,
    "ExpectedResult" bytea NOT NULL,
    "Depth" integer NOT NULL,
    "Questions" integer NOT NULL,
    "WorkerOwned" boolean NOT NULL,
    "ContinueParent" boolean NOT NULL,
    "Attached" boolean NOT NULL,
    "Reserved" boolean NOT NULL,
    "Status" integer NOT NULL,
    "ClosingStatus" integer,
    "ClosingFailure" integer,
    "Failure" integer,
    "ClosingText" bytea,
    "OutcomeText" bytea,
    CONSTRAINT "PK_Tasks" PRIMARY KEY ("Task"),
    CONSTRAINT "AK_Tasks_Root_Task" UNIQUE ("Root", "Task"),
    CONSTRAINT "CK_Outcome" CHECK (("Status" = 5) = ("OutcomeText" IS NOT NULL) AND ("Status" = 6) = ("Failure" IS NOT NULL) AND ("Status" = 4) = ("ClosingStatus" IS NOT NULL) AND ("ClosingStatus" IS NULL OR "ClosingStatus" BETWEEN 5 AND 8) AND ("ClosingStatus" IS NOT DISTINCT FROM 5) = ("ClosingText" IS NOT NULL) AND ("ClosingStatus" IS NOT DISTINCT FROM 6) = ("ClosingFailure" IS NOT NULL)),
    CONSTRAINT "CK_Task" CHECK ("Mode" IN (0,1) AND "Creation" >= 0 AND "Depth" > 0 AND "Questions" >= 0 AND "Status" BETWEEN 0 AND 8 AND ("Mode" = 0 OR ("ParentTask" IS NULL AND NOT "ContinueParent"))),
    CONSTRAINT "FK_Tasks_Runs_ParentThread_ParentRun" FOREIGN KEY ("ParentThread", "ParentRun") REFERENCES af."Runs" ("ThreadId", "Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_Tasks_TaskMembers_Root_ChildThread" FOREIGN KEY ("Root", "ChildThread") REFERENCES af."TaskMembers" ("Root", "Thread") ON DELETE RESTRICT,
    CONSTRAINT "FK_Tasks_TaskMembers_Root_ParentThread" FOREIGN KEY ("Root", "ParentThread") REFERENCES af."TaskMembers" ("Root", "Thread") ON DELETE RESTRICT,
    CONSTRAINT "FK_Tasks_Tasks_Root_ParentTask" FOREIGN KEY ("Root", "ParentTask") REFERENCES af."Tasks" ("Root", "Task") ON DELETE RESTRICT,
    CONSTRAINT "FK_Tasks_ToolInvocations_ParentRun_CallId" FOREIGN KEY ("ParentRun", "CallId") REFERENCES af."ToolInvocations" ("RunId", "CallId") ON DELETE RESTRICT
);


CREATE TABLE af."Questions" (
    "Question" uuid NOT NULL,
    "Task" uuid NOT NULL,
    "AskingRun" uuid NOT NULL,
    "CallId" text NOT NULL,
    "Text" bytea NOT NULL,
    "State" text NOT NULL,
    CONSTRAINT "PK_Questions" PRIMARY KEY ("Question"),
    CONSTRAINT "AK_Questions_Task_Question" UNIQUE ("Task", "Question"),
    CONSTRAINT "CK_Question" CHECK ("State" IN ('Open','Answered','Invalidated')),
    CONSTRAINT "FK_Questions_Tasks_Task" FOREIGN KEY ("Task") REFERENCES af."Tasks" ("Task") ON DELETE RESTRICT,
    CONSTRAINT "FK_Questions_ToolInvocations_AskingRun_CallId" FOREIGN KEY ("AskingRun", "CallId") REFERENCES af."ToolInvocations" ("RunId", "CallId") ON DELETE RESTRICT
);


CREATE UNIQUE INDEX "IX_Answers_AnswerDelivery" ON af."Answers" ("AnswerDelivery");


CREATE UNIQUE INDEX "IX_Answers_ParentRun_CallId" ON af."Answers" ("ParentRun", "CallId");


CREATE UNIQUE INDEX "IX_Answers_QuestionDelivery" ON af."Answers" ("QuestionDelivery");


CREATE INDEX "IX_Answers_Task_Question" ON af."Answers" ("Task", "Question");


CREATE INDEX "IX_Deliveries_Root_Destination" ON af."Deliveries" ("Root", "Destination");


CREATE UNIQUE INDEX "IX_Deliveries_Root_Position" ON af."Deliveries" ("Root", "Position");


CREATE INDEX "IX_Deliveries_Root_State_Destination_Position" ON af."Deliveries" ("Root", "State", "Destination", "Position");


CREATE INDEX "IX_Deliveries_Root_Task" ON af."Deliveries" ("Root", "Task");


CREATE UNIQUE INDEX "IX_Deliveries_Task_Kind" ON af."Deliveries" ("Task", "Kind") WHERE "Kind" IN (0,4);


CREATE UNIQUE INDEX "IX_Deliveries_Task_Question_Kind" ON af."Deliveries" ("Task", "Question", "Kind") WHERE "Kind" IN (2,3);


CREATE UNIQUE INDEX "IX_FrozenPairs_Task_UserOrdinal" ON af."FrozenPairs" ("Task", "UserOrdinal");


CREATE UNIQUE INDEX "IX_Questions_AskingRun_CallId" ON af."Questions" ("AskingRun", "CallId");


CREATE UNIQUE INDEX "IX_Questions_Task" ON af."Questions" ("Task") WHERE "State" = 'Open';


CREATE INDEX "IX_Receipts_Destination_Delivery" ON af."Receipts" ("Destination", "Delivery");


CREATE INDEX "IX_Receipts_Destination_Run" ON af."Receipts" ("Destination", "Run");


CREATE UNIQUE INDEX "IX_Receipts_Root_Admission" ON af."Receipts" ("Root", "Admission");


CREATE UNIQUE INDEX "IX_Receipts_Run" ON af."Receipts" ("Run");


CREATE UNIQUE INDEX "IX_Tasks_ChildThread" ON af."Tasks" ("ChildThread");


CREATE INDEX "IX_Tasks_ParentRun_CallId" ON af."Tasks" ("ParentRun", "CallId");


CREATE UNIQUE INDEX "IX_Tasks_ParentThread_ParentRun_CallId" ON af."Tasks" ("ParentThread", "ParentRun", "CallId");


CREATE INDEX "IX_Tasks_Root_ChildThread" ON af."Tasks" ("Root", "ChildThread");


CREATE UNIQUE INDEX "IX_Tasks_Root_Creation" ON af."Tasks" ("Root", "Creation");


CREATE INDEX "IX_Tasks_Root_Episode" ON af."Tasks" ("Root", "Episode");


CREATE INDEX "IX_Tasks_Root_ParentTask" ON af."Tasks" ("Root", "ParentTask");


CREATE INDEX "IX_Tasks_Root_ParentThread" ON af."Tasks" ("Root", "ParentThread");


CREATE INDEX "IX_Tasks_Root_Reserved_ParentThread" ON af."Tasks" ("Root", "Reserved", "ParentThread");


ALTER TABLE af."Answers" ADD CONSTRAINT "FK_Answers_Deliveries_AnswerDelivery" FOREIGN KEY ("AnswerDelivery") REFERENCES af."Deliveries" ("Delivery") ON DELETE RESTRICT;


ALTER TABLE af."Answers" ADD CONSTRAINT "FK_Answers_Questions_Task_Question" FOREIGN KEY ("Task", "Question") REFERENCES af."Questions" ("Task", "Question") ON DELETE RESTRICT;


ALTER TABLE af."Answers" ADD CONSTRAINT "FK_Answers_Receipts_QuestionDelivery" FOREIGN KEY ("QuestionDelivery") REFERENCES af."Receipts" ("Delivery") ON DELETE RESTRICT;


ALTER TABLE af."Answers" ADD CONSTRAINT "FK_Answers_ToolInvocations_ParentRun_CallId" FOREIGN KEY ("ParentRun", "CallId") REFERENCES af."ToolInvocations" ("RunId", "CallId") ON DELETE RESTRICT;


ALTER TABLE af."Deliveries" ADD CONSTRAINT "FK_Deliveries_Questions_Task_Question" FOREIGN KEY ("Task", "Question") REFERENCES af."Questions" ("Task", "Question") ON DELETE RESTRICT;


ALTER TABLE af."Deliveries" ADD CONSTRAINT "FK_Deliveries_Tasks_Root_Task" FOREIGN KEY ("Root", "Task") REFERENCES af."Tasks" ("Root", "Task") ON DELETE RESTRICT;


ALTER TABLE af."FrozenPairs" ADD CONSTRAINT "FK_FrozenPairs_Tasks_Task" FOREIGN KEY ("Task") REFERENCES af."Tasks" ("Task") ON DELETE RESTRICT;
