using System.IO.Pipelines;
using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;

namespace WebApiChecks;

// Replace only Kestrel's socket transport. TLS and HTTP run on the server's normal pipeline.
internal sealed class MemoryTransport : IConnectionListenerFactory
{
    private readonly Channel<ConnectionContext> _pending = Channel.CreateUnbounded<ConnectionContext>();
    internal readonly List<EndPoint> Bound = [];
    internal bool Unbound => _pending.Reader.Completion.IsCompletedSuccessfully;

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        Bound.Add(endpoint);
        return ValueTask.FromResult<IConnectionListener>(new Listener(endpoint, _pending));
    }

    private sealed class Listener(EndPoint endpoint, Channel<ConnectionContext> pending) : IConnectionListener
    {
        public EndPoint EndPoint => endpoint;
        public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            while (await pending.Reader.WaitToReadAsync(cancellationToken))
                if (pending.Reader.TryRead(out var connection)) return connection;
            return null;
        }

        public ValueTask UnbindAsync(CancellationToken cancellationToken = default)
        {
            pending.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => UnbindAsync();
    }

    internal async Task ExchangeAsync(Func<Stream, Task> exchange, CancellationToken ct)
    {
        var request = new Pipe();
        var response = new Pipe();
        using var disconnected = new CancellationTokenSource();
        var connection = new ServerConnection
        {
            Transport = new DuplexPipe(request.Reader, response.Writer),
            Application = new DuplexPipe(response.Reader, request.Writer),
            LocalEndPoint = Bound.Single(),
            RemoteEndPoint = new IPEndPoint(IPAddress.Parse("192.168.3.131"), 50000),
            ConnectionClosed = disconnected.Token
        };
        if (!_pending.Writer.TryWrite(connection)) throw new InvalidOperationException("Listener already closed");
        try
        {
            using var input = response.Reader.AsStream();
            using var output = request.Writer.AsStream();
            using var client = new ClientStream(input, output);
            await exchange(client);
        }
        finally
        {
            await disconnected.CancelAsync();
            // A zero request count is meaningful only after Kestrel has finished this connection.
            await connection.Finished.Task.WaitAsync(ct);
        }
    }

    private sealed class ServerConnection : DefaultConnectionContext
    {
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask DisposeAsync()
        {
            await Transport.Input.CompleteAsync();
            await Transport.Output.CompleteAsync();
            await base.DisposeAsync();
            Finished.TrySetResult();
        }
    }

    private sealed record DuplexPipe(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    private sealed class ClientStream(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
    }
}
