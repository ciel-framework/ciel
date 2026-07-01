namespace Ciel.Birb;

internal class HandlerFuncWrapper(HandlerAsync handlerAsync) : IHandler
{
    public Task HandleAsync(Request req, ResponseWriter resp, CancellationToken ct = default)
    {
        return handlerAsync(req, resp, ct);
    }
}