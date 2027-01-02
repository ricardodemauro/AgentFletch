using AgentFletch;
using AgentFletch.FileSystemConsumer;

var project = Directory.CreateTempSubdirectory();
try
{
    await EditingTask.VerifyAsync(project, new InMemoryAgentStore(), CancellationToken.None);
    Console.WriteLine("PASS scoped filesystem edit, change note and exact diff");
}
finally { project.Delete(true); }
