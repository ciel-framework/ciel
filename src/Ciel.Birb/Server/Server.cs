using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Ciel.Birb;

public class Server(IHandler handler, ILogger logger, Configs configs) {

    private int _activeCount = 0;
    private readonly TaskCompletionSource _drainTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    
    private async Task HandleClientAsync(TcpClient client, CancellationToken ct = default) {
        Interlocked.Increment(ref _activeCount);
        var stream = new BufferedStream(client.GetStream(), 8192);
        var keepAlive = true;

        try {
            while (!ct.IsCancellationRequested && keepAlive) {
                var request = await Request.ReadHeaderAsync(stream, ct);
                var connectionHeader = request.Headers.First(Header.Connection) ?? "keep-alive";
                if (connectionHeader == "close") keepAlive = false;

                logger.LogInformation("{Method} {RawPath} {Version}", request.Method, request.RawPath, request.Version);

                var response = new ResponseWriterImpl(stream);
                response.Headers.Add(Header.Server, configs.Name);

                await handler.HandleAsync(request, response, ct);

                connectionHeader = response.Headers.First(Header.Connection) ?? "keep-alive";
                if (connectionHeader == "close") keepAlive = false;

                await stream.FlushAsync(ct);
                await request.DrainAsync(ct);
            }
        }
        catch (OperationCanceledException) {
            logger.LogInformation("Force-closed {Endpoint} during shutdown", client.Client.RemoteEndPoint);
        }
        catch (Exception e) {
            logger.LogError(e, "Error handling client {Endpoint}", client.Client.RemoteEndPoint);
        }
        finally {
            client.Dispose();
            if (Interlocked.Decrement(ref _activeCount) == 0)
                _drainTcs.TrySetResult();
        }
    }

    public async Task ServeAsync(CancellationToken ct = default) {
        using CancellationTokenSource forceCts = new();
        var listener = TcpListener.Create(configs.Port);
        listener.Start();

        logger.LogInformation("{Configs} listening on http://{Endpoint}…", configs.Name, listener.LocalEndpoint);

        try {
            while (true) {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = HandleClientAsync(client, forceCts.Token);
            }
        }
        catch (OperationCanceledException e) { }
        
        listener.Stop();
        
        logger.LogInformation("{Configs} gracefully stopping... ({Delay})", configs.Name, configs.Grace);

        if (_activeCount == 0)
            return;
        
        var completed = await Task.WhenAny(
            _drainTcs.Task,
            Task.Delay(configs.Grace, CancellationToken.None)
        );

        if (completed != _drainTcs.Task)
        {
            await forceCts.CancelAsync();
        }
    }

    public static Task ServeAsync(IHandler handler, Configs? configs = null) {
        configs ??= new Configs();
        var logger = configs.Logger;

        if (logger == null) {
            var factory = LoggerFactory.Create(builder => { builder.AddConsole(); });
            logger = factory.CreateLogger(configs.Name);
        }

        return new Server(handler, logger, configs).ServeAsync();
    }

    public static Task ServeAsync(HandlerAsync handler, Configs? configs = null) {
        return ServeAsync(IHandler.From(handler), configs);
    }
}