using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class DelegationTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TaskRoots",
                columns: table => new
                {
                    Root = table.Column<Guid>(type: "TEXT", nullable: false),
                    Factory = table.Column<bool>(type: "INTEGER", nullable: false),
                    Paused = table.Column<bool>(type: "INTEGER", nullable: false),
                    WakeCompletion = table.Column<bool>(type: "INTEGER", nullable: false),
                    WakeClarification = table.Column<bool>(type: "INTEGER", nullable: false),
                    Policy = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangeSequence = table.Column<long>(type: "INTEGER", nullable: false),
                    NextPosition = table.Column<long>(type: "INTEGER", nullable: false),
                    NextCreation = table.Column<long>(type: "INTEGER", nullable: false),
                    NextAdmission = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRoots", x => x.Root);
                    table.CheckConstraint("CK_Root", "Version >= 0 AND ChangeSequence >= Version AND NextPosition >= 0 AND NextCreation >= 0 AND NextAdmission >= 0 AND Paused IN (0,1) AND WakeCompletion IN (0,1) AND WakeClarification IN (0,1) AND Factory IN (0,1)");
                    table.ForeignKey(
                        name: "FK_TaskRoots_Threads_Root",
                        column: x => x.Root,
                        principalTable: "Threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskCommits",
                columns: table => new
                {
                    Operation = table.Column<Guid>(type: "TEXT", nullable: false),
                    Root = table.Column<Guid>(type: "TEXT", nullable: false),
                    ChangeSequence = table.Column<long>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Digest = table.Column<string>(type: "TEXT", nullable: false),
                    Run = table.Column<Guid>(type: "TEXT", nullable: true),
                    Revision = table.Column<long>(type: "INTEGER", nullable: true),
                    ObservationDigest = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskCommits", x => x.Operation);
                    table.CheckConstraint("CK_Stamp", "Version >= 0 AND ChangeSequence >= Version AND (Kind IN ('Recover','ClearEffectHold')) = (ObservationDigest IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_TaskCommits_TaskRoots_Root",
                        column: x => x.Root,
                        principalTable: "TaskRoots",
                        principalColumn: "Root",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskMembers",
                columns: table => new
                {
                    Thread = table.Column<Guid>(type: "TEXT", nullable: false),
                    Root = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskMembers", x => x.Thread);
                    table.UniqueConstraint("AK_TaskMembers_Root_Thread", x => new { x.Root, x.Thread });
                    table.ForeignKey(
                        name: "FK_TaskMembers_TaskRoots_Root",
                        column: x => x.Root,
                        principalTable: "TaskRoots",
                        principalColumn: "Root",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TaskMembers_Threads_Thread",
                        column: x => x.Thread,
                        principalTable: "Threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskRuns",
                columns: table => new
                {
                    Run = table.Column<Guid>(type: "TEXT", nullable: false),
                    Root = table.Column<Guid>(type: "TEXT", nullable: false),
                    Thread = table.Column<Guid>(type: "TEXT", nullable: false),
                    Episode = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerNonce = table.Column<Guid>(type: "TEXT", nullable: false),
                    StopRequested = table.Column<bool>(type: "INTEGER", nullable: false),
                    AtQueueCap = table.Column<bool>(type: "INTEGER", nullable: false),
                    EffectHold = table.Column<bool>(type: "INTEGER", nullable: false),
                    RecoveryOperation = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRuns", x => x.Run);
                    table.CheckConstraint("CK_TaskRun", "EffectHold IN (0,1) AND StopRequested IN (0,1) AND AtQueueCap IN (0,1)");
                    table.ForeignKey(
                        name: "FK_TaskRuns_Runs_Thread_Run",
                        columns: x => new { x.Thread, x.Run },
                        principalTable: "Runs",
                        principalColumns: new[] { "ThreadId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TaskRuns_TaskMembers_Root_Thread",
                        columns: x => new { x.Root, x.Thread },
                        principalTable: "TaskMembers",
                        principalColumns: new[] { "Root", "Thread" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Tasks",
                columns: table => new
                {
                    Task = table.Column<Guid>(type: "TEXT", nullable: false),
                    Root = table.Column<Guid>(type: "TEXT", nullable: false),
                    ParentThread = table.Column<Guid>(type: "TEXT", nullable: false),
                    ParentRun = table.Column<Guid>(type: "TEXT", nullable: false),
                    ChildThread = table.Column<Guid>(type: "TEXT", nullable: false),
                    Episode = table.Column<Guid>(type: "TEXT", nullable: false),
                    ParentTask = table.Column<Guid>(type: "TEXT", nullable: true),
                    Creation = table.Column<long>(type: "INTEGER", nullable: false),
                    Mode = table.Column<int>(type: "INTEGER", nullable: false),
                    CallId = table.Column<string>(type: "TEXT", nullable: false),
                    TargetId = table.Column<string>(type: "TEXT", nullable: false),
                    Objective = table.Column<string>(type: "TEXT", nullable: false),
                    RelevantContext = table.Column<string>(type: "TEXT", nullable: false),
                    PriorDecisions = table.Column<string>(type: "TEXT", nullable: false),
                    Constraints = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedResult = table.Column<string>(type: "TEXT", nullable: false),
                    Depth = table.Column<int>(type: "INTEGER", nullable: false),
                    Questions = table.Column<int>(type: "INTEGER", nullable: false),
                    WorkerOwned = table.Column<bool>(type: "INTEGER", nullable: false),
                    ContinueParent = table.Column<bool>(type: "INTEGER", nullable: false),
                    Attached = table.Column<bool>(type: "INTEGER", nullable: false),
                    Reserved = table.Column<bool>(type: "INTEGER", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    ClosingStatus = table.Column<int>(type: "INTEGER", nullable: true),
                    ClosingFailure = table.Column<int>(type: "INTEGER", nullable: true),
                    Failure = table.Column<int>(type: "INTEGER", nullable: true),
                    ClosingText = table.Column<string>(type: "TEXT", nullable: true),
                    OutcomeText = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tasks", x => x.Task);
                    table.UniqueConstraint("AK_Tasks_Root_Task", x => new { x.Root, x.Task });
                    table.CheckConstraint("CK_Outcome", "(Status = 5) = (OutcomeText IS NOT NULL) AND (Status = 6) = (Failure IS NOT NULL) AND (Status = 4) = (ClosingStatus IS NOT NULL) AND (ClosingStatus IS NULL OR ClosingStatus BETWEEN 5 AND 8) AND (ClosingStatus IS 5) = (ClosingText IS NOT NULL) AND (ClosingStatus IS 6) = (ClosingFailure IS NOT NULL)");
                    table.CheckConstraint("CK_Task", "Mode IN (0,1) AND Creation >= 0 AND Depth > 0 AND Questions >= 0 AND Status BETWEEN 0 AND 8 AND (Mode = 0 OR (ParentTask IS NULL AND ContinueParent = 0)) AND WorkerOwned IN (0,1) AND ContinueParent IN (0,1) AND Attached IN (0,1) AND Reserved IN (0,1)");
                    table.ForeignKey(
                        name: "FK_Tasks_Runs_ParentThread_ParentRun",
                        columns: x => new { x.ParentThread, x.ParentRun },
                        principalTable: "Runs",
                        principalColumns: new[] { "ThreadId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Tasks_TaskMembers_Root_ChildThread",
                        columns: x => new { x.Root, x.ChildThread },
                        principalTable: "TaskMembers",
                        principalColumns: new[] { "Root", "Thread" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Tasks_TaskMembers_Root_ParentThread",
                        columns: x => new { x.Root, x.ParentThread },
                        principalTable: "TaskMembers",
                        principalColumns: new[] { "Root", "Thread" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Tasks_Tasks_Root_ParentTask",
                        columns: x => new { x.Root, x.ParentTask },
                        principalTable: "Tasks",
                        principalColumns: new[] { "Root", "Task" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Tasks_ToolInvocations_ParentRun_CallId",
                        columns: x => new { x.ParentRun, x.CallId },
                        principalTable: "ToolInvocations",
                        principalColumns: new[] { "RunId", "CallId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FrozenPairs",
                columns: table => new
                {
                    Task = table.Column<Guid>(type: "TEXT", nullable: false),
                    PairPosition = table.Column<long>(type: "INTEGER", nullable: false),
                    UserOrdinal = table.Column<long>(type: "INTEGER", nullable: false),
                    UserMessage = table.Column<string>(type: "TEXT", nullable: false),
                    FinalMessage = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FrozenPairs", x => new { x.Task, x.PairPosition });
                    table.CheckConstraint("CK_Pair", "PairPosition >= 0 AND UserOrdinal >= 0");
                    table.ForeignKey(
                        name: "FK_FrozenPairs_Tasks_Task",
                        column: x => x.Task,
                        principalTable: "Tasks",
                        principalColumn: "Task",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Questions",
                columns: table => new
                {
                    Question = table.Column<Guid>(type: "TEXT", nullable: false),
                    Task = table.Column<Guid>(type: "TEXT", nullable: false),
                    AskingRun = table.Column<Guid>(type: "TEXT", nullable: false),
                    CallId = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Questions", x => x.Question);
                    table.UniqueConstraint("AK_Questions_Task_Question", x => new { x.Task, x.Question });
                    table.CheckConstraint("CK_Question", "State IN ('Open','Answered','Invalidated')");
                    table.ForeignKey(
                        name: "FK_Questions_Tasks_Task",
                        column: x => x.Task,
                        principalTable: "Tasks",
                        principalColumn: "Task",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Questions_ToolInvocations_AskingRun_CallId",
                        columns: x => new { x.AskingRun, x.CallId },
                        principalTable: "ToolInvocations",
                        principalColumns: new[] { "RunId", "CallId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Deliveries",
                columns: table => new
                {
                    Delivery = table.Column<Guid>(type: "TEXT", nullable: false),
                    Root = table.Column<Guid>(type: "TEXT", nullable: false),
                    Task = table.Column<Guid>(type: "TEXT", nullable: false),
                    Destination = table.Column<Guid>(type: "TEXT", nullable: false),
                    Position = table.Column<long>(type: "INTEGER", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Question = table.Column<Guid>(type: "TEXT", nullable: true),
                    Text = table.Column<string>(type: "TEXT", nullable: true),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Requested = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deliveries", x => x.Delivery);
                    table.UniqueConstraint("AK_Deliveries_Destination_Delivery", x => new { x.Destination, x.Delivery });
                    table.CheckConstraint("CK_Delivery", "Kind BETWEEN 0 AND 4 AND Position >= 0 AND State IN ('Pending','Consumed','Retired') AND (Requested = 0 OR (Requested = 1 AND State = 'Pending')) AND (Kind IN (2,3)) = (Question IS NOT NULL) AND (Kind IN (2,3)) = (Text IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_Deliveries_Questions_Task_Question",
                        columns: x => new { x.Task, x.Question },
                        principalTable: "Questions",
                        principalColumns: new[] { "Task", "Question" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Deliveries_TaskMembers_Root_Destination",
                        columns: x => new { x.Root, x.Destination },
                        principalTable: "TaskMembers",
                        principalColumns: new[] { "Root", "Thread" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Deliveries_Tasks_Root_Task",
                        columns: x => new { x.Root, x.Task },
                        principalTable: "Tasks",
                        principalColumns: new[] { "Root", "Task" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Receipts",
                columns: table => new
                {
                    Delivery = table.Column<Guid>(type: "TEXT", nullable: false),
                    Destination = table.Column<Guid>(type: "TEXT", nullable: false),
                    Run = table.Column<Guid>(type: "TEXT", nullable: false),
                    Root = table.Column<Guid>(type: "TEXT", nullable: false),
                    Admission = table.Column<long>(type: "INTEGER", nullable: false),
                    Authorized = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Receipts", x => x.Delivery);
                    table.CheckConstraint("CK_Receipt", "Admission >= 0 AND Authorized IN (0,1)");
                    table.ForeignKey(
                        name: "FK_Receipts_Deliveries_Destination_Delivery",
                        columns: x => new { x.Destination, x.Delivery },
                        principalTable: "Deliveries",
                        principalColumns: new[] { "Destination", "Delivery" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Receipts_Runs_Destination_Run",
                        columns: x => new { x.Destination, x.Run },
                        principalTable: "Runs",
                        principalColumns: new[] { "ThreadId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Receipts_TaskRoots_Root",
                        column: x => x.Root,
                        principalTable: "TaskRoots",
                        principalColumn: "Root",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Receipts_TaskRuns_Run",
                        column: x => x.Run,
                        principalTable: "TaskRuns",
                        principalColumn: "Run",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Answers",
                columns: table => new
                {
                    Question = table.Column<Guid>(type: "TEXT", nullable: false),
                    Task = table.Column<Guid>(type: "TEXT", nullable: false),
                    QuestionDelivery = table.Column<Guid>(type: "TEXT", nullable: false),
                    ParentRun = table.Column<Guid>(type: "TEXT", nullable: false),
                    AnswerDelivery = table.Column<Guid>(type: "TEXT", nullable: false),
                    CallId = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Answers", x => x.Question);
                    table.ForeignKey(
                        name: "FK_Answers_Deliveries_AnswerDelivery",
                        column: x => x.AnswerDelivery,
                        principalTable: "Deliveries",
                        principalColumn: "Delivery",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Answers_Questions_Task_Question",
                        columns: x => new { x.Task, x.Question },
                        principalTable: "Questions",
                        principalColumns: new[] { "Task", "Question" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Answers_Receipts_QuestionDelivery",
                        column: x => x.QuestionDelivery,
                        principalTable: "Receipts",
                        principalColumn: "Delivery",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Answers_ToolInvocations_ParentRun_CallId",
                        columns: x => new { x.ParentRun, x.CallId },
                        principalTable: "ToolInvocations",
                        principalColumns: new[] { "RunId", "CallId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Answers_AnswerDelivery",
                table: "Answers",
                column: "AnswerDelivery",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Answers_ParentRun_CallId",
                table: "Answers",
                columns: new[] { "ParentRun", "CallId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Answers_QuestionDelivery",
                table: "Answers",
                column: "QuestionDelivery",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Answers_Task_Question",
                table: "Answers",
                columns: new[] { "Task", "Question" });

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_Root_Destination",
                table: "Deliveries",
                columns: new[] { "Root", "Destination" });

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_Root_Position",
                table: "Deliveries",
                columns: new[] { "Root", "Position" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_Root_State_Destination_Position",
                table: "Deliveries",
                columns: new[] { "Root", "State", "Destination", "Position" });

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_Root_Task",
                table: "Deliveries",
                columns: new[] { "Root", "Task" });

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_Task_Kind",
                table: "Deliveries",
                columns: new[] { "Task", "Kind" },
                unique: true,
                filter: "Kind IN (0,4)");

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_Task_Question_Kind",
                table: "Deliveries",
                columns: new[] { "Task", "Question", "Kind" },
                unique: true,
                filter: "Kind IN (2,3)");

            migrationBuilder.CreateIndex(
                name: "IX_FrozenPairs_Task_UserOrdinal",
                table: "FrozenPairs",
                columns: new[] { "Task", "UserOrdinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Questions_AskingRun_CallId",
                table: "Questions",
                columns: new[] { "AskingRun", "CallId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Questions_Task",
                table: "Questions",
                column: "Task",
                unique: true,
                filter: "State = 'Open'");

            migrationBuilder.CreateIndex(
                name: "IX_Receipts_Destination_Delivery",
                table: "Receipts",
                columns: new[] { "Destination", "Delivery" });

            migrationBuilder.CreateIndex(
                name: "IX_Receipts_Destination_Run",
                table: "Receipts",
                columns: new[] { "Destination", "Run" });

            migrationBuilder.CreateIndex(
                name: "IX_Receipts_Root_Admission",
                table: "Receipts",
                columns: new[] { "Root", "Admission" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Receipts_Run",
                table: "Receipts",
                column: "Run",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskCommits_Root_ChangeSequence",
                table: "TaskCommits",
                columns: new[] { "Root", "ChangeSequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskCommits_Root_Run",
                table: "TaskCommits",
                columns: new[] { "Root", "Run" },
                unique: true,
                filter: "Kind = 'ClearEffectHold'");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_RecoveryOperation",
                table: "TaskRuns",
                column: "RecoveryOperation",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_Root_EffectHold",
                table: "TaskRuns",
                columns: new[] { "Root", "EffectHold" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_Root_Thread",
                table: "TaskRuns",
                columns: new[] { "Root", "Thread" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_Thread_Run",
                table: "TaskRuns",
                columns: new[] { "Thread", "Run" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_ChildThread",
                table: "Tasks",
                column: "ChildThread",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_ParentRun_CallId",
                table: "Tasks",
                columns: new[] { "ParentRun", "CallId" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_ParentThread_ParentRun_CallId",
                table: "Tasks",
                columns: new[] { "ParentThread", "ParentRun", "CallId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_Root_ChildThread",
                table: "Tasks",
                columns: new[] { "Root", "ChildThread" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_Root_Creation",
                table: "Tasks",
                columns: new[] { "Root", "Creation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_Root_Episode",
                table: "Tasks",
                columns: new[] { "Root", "Episode" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_Root_ParentTask",
                table: "Tasks",
                columns: new[] { "Root", "ParentTask" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_Root_ParentThread",
                table: "Tasks",
                columns: new[] { "Root", "ParentThread" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_Root_Reserved_ParentThread",
                table: "Tasks",
                columns: new[] { "Root", "Reserved", "ParentThread" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Answers");

            migrationBuilder.DropTable(
                name: "FrozenPairs");

            migrationBuilder.DropTable(
                name: "TaskCommits");

            migrationBuilder.DropTable(
                name: "Receipts");

            migrationBuilder.DropTable(
                name: "Deliveries");

            migrationBuilder.DropTable(
                name: "TaskRuns");

            migrationBuilder.DropTable(
                name: "Questions");

            migrationBuilder.DropTable(
                name: "Tasks");

            migrationBuilder.DropTable(
                name: "TaskMembers");

            migrationBuilder.DropTable(
                name: "TaskRoots");
        }
    }
}
