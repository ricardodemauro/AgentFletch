using System.IO.Pipes;
using System.Net;

// Test controller owns two inherited anonymous pipes. No listener, URL override or real key.
internal sealed class PrivatePipe(string output, string input, bool workspace)
{
    private readonly AnonymousPipeClientStream send = new(PipeDirection.Out, output);
    private readonly AnonymousPipeClientStream receive = new(PipeDirection.In, input);
    private readonly int maximum = workspace ? 5 : 2;
    private int count;

    internal sealed class Handler(PrivatePipe pipe) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref pipe.count) > pipe.maximum ||
                request.RequestUri?.OriginalString != "https://ollama.com/v1/chat/completions" ||
                request.Method != HttpMethod.Post || request.Headers.Authorization?.Parameter != "fixture-ollama-secret" ||
                request.Content?.Headers.ContentLength is not (> 0 and <= 8192))
                throw new InvalidDataException();
            var body = await request.Content.ReadAsByteArrayAsync(token);
            await pipe.send.WriteAsync(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(body.Length)), token);
            await pipe.send.WriteAsync(body, token);
            byte[] header = new byte[4];
            await pipe.receive.ReadExactlyAsync(header, token);
            var size = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header));
            if (size is <= 0 or > 1048576) throw new InvalidDataException();
            byte[] reply = new byte[size];
            await pipe.receive.ReadExactlyAsync(reply, token);
            return new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(reply) { Headers = { ContentType = new("text/event-stream") } }
            };
        }
    }
}
