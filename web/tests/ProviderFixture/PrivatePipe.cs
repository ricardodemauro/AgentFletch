using System.IO.Pipes;
using System.Net;

// Test controller owns two inherited anonymous pipes. No listener, URL override or real key.
internal sealed class PrivatePipe(string output, string input, int limit, string? capture, bool hybrid)
{
    private readonly AnonymousPipeClientStream send = new(PipeDirection.Out, output);
    private readonly AnonymousPipeClientStream receive = new(PipeDirection.In, input);
    private readonly ExchangeGate gate = new(limit);
    private readonly string? offline = capture;

    private readonly bool expanded = hybrid;

    internal static void CheckSize(long? size, bool hybrid)
    {
        if (size is not > 0 || size > (hybrid ? 16384 : 8192)) throw new InvalidDataException();
    }

    internal sealed class Handler(PrivatePipe pipe) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            pipe.gate.Begin();
            if (request.RequestUri?.OriginalString != "https://ollama.com/v1/chat/completions" ||
                request.Method != HttpMethod.Post || request.Headers.Authorization?.Parameter != "fixture-ollama-secret" ||
                request.Content == null)
                throw new InvalidDataException();
            CheckSize(request.Content.Headers.ContentLength, pipe.expanded);
            var body = await request.Content.ReadAsByteArrayAsync(token);
            await pipe.send.WriteAsync(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(body.Length)), token);
            await pipe.send.WriteAsync(body, token);
            if (pipe.offline != null)
            {
                // Feed the actual handoff fixture's SSE through the same admission checks.
                using var mock = new HttpMessageInvoker(new Offline(pipe.offline));
                using var response = await mock.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                var sample = await response.Content.ReadAsByteArrayAsync(token);
                await pipe.send.WriteAsync(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(sample.Length)), token);
                await pipe.send.WriteAsync(sample, token);
            }
            byte[] header = new byte[4];
            await pipe.receive.ReadExactlyAsync(header, token);
            var size = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header));
            if (size is <= 0 or > 1048576) throw new InvalidDataException();
            byte[] reply = new byte[size];
            await pipe.receive.ReadExactlyAsync(reply, token);
            pipe.gate.Finish();
            return new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(reply) { Headers = { ContentType = new("text/event-stream") } }
            };
        }
    }
}

// One request and one settled response per pipe. A collision poisons the
// session. A failed or cancelled exchange never releases its reservation.
internal sealed class ExchangeGate(int limit)
{
    private readonly object sync = new();
    private bool busy;
    private int remaining = limit;

    internal void Begin()
    {
        lock (sync)
        {
            if (busy || remaining <= 0)
            {
                remaining = -1;
                throw new InvalidDataException();
            }
            remaining--;
            busy = true;
        }
    }

    internal void Finish()
    {
        lock (sync)
        {
            if (!busy || remaining < 0) throw new InvalidDataException();
            busy = false;
        }
    }
}

internal sealed class NoDispatch : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Oversized request reached transport.");
}
