using AgentFletch.FileSystemConsumer;

await EditingTask.VerifyAsync(CancellationToken.None);
Console.WriteLine("PASS scoped filesystem edit, change note and exact diff");
