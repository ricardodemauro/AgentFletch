using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// One host lifetime. Optional in-process observers are supplied only by the test executable.
internal sealed class LocalTelemetry : IDisposable
{
    private TracerProvider? traces;
    private MeterProvider? metrics;
    internal bool Enabled => traces != null && metrics != null;

    internal LocalTelemetry(BaseProcessor<Activity>? observer = null, MetricReader? reader = null)
    {
        if (Environment.GetEnvironmentVariable("AGENTFLETCH_OTEL") != "local") return;
        try
        {
            var trace = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(ResourceBuilder.CreateEmpty())
                .SetSampler(new AlwaysOnSampler()).AddSource("AgentFletch");
            if (observer != null) trace.AddProcessor(observer);
            traces = trace.Build();

            var meter = Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(ResourceBuilder.CreateEmpty()).AddMeter("AgentFletch");
            if (reader != null) meter.AddReader(reader);
            metrics = meter.Build();
        }
        catch (Exception) { Dispose(); }
    }

    public void Dispose()
    {
        try { metrics?.Dispose(); } catch (Exception) { }
        try { traces?.Dispose(); } catch (Exception) { }
        metrics = null;
        traces = null;
    }
}
