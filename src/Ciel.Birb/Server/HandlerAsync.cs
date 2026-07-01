namespace Ciel.Birb;

public delegate Task HandlerAsync(Request req, ResponseWriter resp, CancellationToken ct = default);