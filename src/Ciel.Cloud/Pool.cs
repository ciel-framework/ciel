using System.Data;
using System.Data.Common;
using System.Threading.Channels;

namespace Ciel.Cloud;

public abstract class Connection : IAsyncDisposable {
    public Pool Pool { get; }

    internal bool IsBroken { get; private set; }
    internal bool IsInUse { get; private set; }
    internal DateTime CreatedAt { get; }
    internal DateTime LastUsedAt { get; private set; }

    protected readonly DbConnection Inner;

    protected Connection(DbConnection inner, Pool pool) {
        this.Inner = inner;
        Pool = pool;
        CreatedAt = DateTime.UtcNow;
        LastUsedAt = DateTime.UtcNow;
    }

    protected internal void MarkBroken() => IsBroken = true;

    internal void MarkAcquired() {
        IsInUse = true;
        LastUsedAt = DateTime.UtcNow;
    }

    internal void MarkReturned() {
        IsInUse = false;
        LastUsedAt = DateTime.UtcNow;
    }

    protected internal abstract Task<bool> PingAsync();
    protected internal async ValueTask Disconnect() => await Inner.DisposeAsync();

    public ConnectionState State => Inner.State;
    public string Database => Inner.Database;

    public IDbCommand CreateCommand() {
        try {
            return CreateCommandCore();
        }
        catch (Exception e) when (IsConnectionError(e)) {
            MarkBroken();
            throw;
        }
    }

    public async Task<IDbTransaction> BeginTransactionAsync(CancellationToken ct = default) {
        try {
            return await BeginTransactionAsyncCore(ct);
        }
        catch (Exception e) when (IsConnectionError(e)) {
            MarkBroken();
            throw;
        }
    }

    protected virtual IDbCommand CreateCommandCore() => Inner.CreateCommand();

    protected virtual async Task<IDbTransaction> BeginTransactionAsyncCore(CancellationToken ct) =>
        await Inner.BeginTransactionAsync(ct);

    protected abstract bool IsConnectionError(Exception e);

    public async ValueTask DisposeAsync() => await Pool.Release(this);
}

public abstract class ConnectionFactory {
    protected IReadOnlyDictionary<string, string> Parameters { get; }
    protected string ConnectionString { get; }

    protected ConnectionFactory(Dictionary<string, string> parameters) {
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        ConnectionString = string.Join(";", parameters.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    public abstract Task<Connection> Create(Pool pool);
}

internal enum PoolState {
    Created = 0,
    Open = 1,
    Disposed = 2
}

public class Pool : IAsyncDisposable {
    public int MaxSize { get; }
    public int MinSize { get; }
    public TimeSpan AcquireTimeout { get; }
    public TimeSpan ConnectionLifetime { get; }
    public TimeSpan ConnectionIdleTimeout { get; }
    public TimeSpan MaintenanceInterval { get; }
    public bool ValidateOnAcquire { get; }

    public bool IsOpen => _state == (int)PoolState.Open;
    public int TotalConnections => _all.Count;
    public int IdleConnections => _queue.Reader.Count;
    public int ActiveConnections => TotalConnections - IdleConnections;

    private readonly Channel<Connection> _queue;
    private readonly SemaphoreSlim _semaphore;
    private readonly HashSet<Connection> _all;
    private readonly SemaphoreSlim _allLock = new(1, 1);
    private readonly ConnectionFactory _factory;
    private readonly CancellationTokenSource _cts = new();
    private Task? _maintenance;
    private int _state = (int)PoolState.Created;

    public Pool(
        ConnectionFactory factory,
        int maxSize,
        int minSize,
        TimeSpan acquireTimeout,
        TimeSpan connectionLifetime,
        TimeSpan connectionIdleTimeout,
        TimeSpan maintenanceInterval,
        bool validateOnAcquire = false
    ) {
        ArgumentNullException.ThrowIfNull(factory);
        if (maxSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSize), "MaxSize must be greater than 0.");

        if (minSize < 0)
            throw new ArgumentOutOfRangeException(nameof(minSize), "MinSize must be non-negative.");

        if (minSize > maxSize)
            throw new ArgumentException("MinSize cannot exceed MaxSize.");

        if (acquireTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(acquireTimeout));

        if (connectionLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(connectionLifetime));

        if (connectionIdleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(connectionIdleTimeout));

        if (maintenanceInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maintenanceInterval));

        MaxSize = maxSize;
        MinSize = minSize;
        AcquireTimeout = acquireTimeout;
        ConnectionLifetime = connectionLifetime;
        ConnectionIdleTimeout = connectionIdleTimeout;
        MaintenanceInterval = maintenanceInterval;
        ValidateOnAcquire = validateOnAcquire;
        _factory = factory;
        _queue = Channel.CreateUnbounded<Connection>();
        _semaphore = new SemaphoreSlim(maxSize, maxSize);
        _all = new HashSet<Connection>();
    }

    public async Task OpenAsync(CancellationToken ct = default) {
        if (Interlocked.CompareExchange(ref _state, (int)PoolState.Open, (int)PoolState.Created) !=
            (int)PoolState.Created)
            throw new InvalidOperationException("Pool is already open or has been disposed.");

        for (var i = 0; i < MinSize; i++) {
            bool acquired = await _semaphore.WaitAsync(TimeSpan.Zero, ct);
            if (!acquired) break;

            try {
                var con = await CreateConnection(ct);
                _queue.Writer.TryWrite(con);
                _semaphore.Release();
            }
            catch {
                _semaphore.Release();
                throw;
            }
        }

        _maintenance = RunMaintenanceLoop(_cts.Token);
    }

    public async Task<Connection> Acquire(CancellationToken ct = default) {
        if (_state != (int)PoolState.Open)
            throw new InvalidOperationException("Pool is not open.");

        bool acquired = await _semaphore.WaitAsync(AcquireTimeout, ct);
        if (!acquired)
            throw new TimeoutException("Could not acquire a connection from the pool.");

        if (_state != (int)PoolState.Open) {
            _semaphore.Release();
            throw new InvalidOperationException("Pool was disposed while waiting for a connection.");
        }

        while (_queue.Reader.TryRead(out var con)) {
            if (!await ShouldEvict(con, ping: ValidateOnAcquire)) {
                con.MarkAcquired();
                return con;
            }

            await Evict(con);
        }

        try {
            var fresh = await CreateConnection(ct);
            fresh.MarkAcquired();
            return fresh;
        }
        catch {
            _semaphore.Release();
            throw;
        }
    }

    public async Task Release(Connection con) {
        con.MarkReturned();

        if (_state == (int)PoolState.Disposed)
            return;

        if (await ShouldEvict(con, ping: false))
            await Evict(con);
        else
            _queue.Writer.TryWrite(con);

        _semaphore.Release();
    }

    private async Task<bool> ShouldEvict(Connection con, bool ping) {
        if (con.IsInUse) return false;
        if (con.IsBroken) return true;
        if (DateTime.UtcNow - con.CreatedAt > ConnectionLifetime) return true;
        if (DateTime.UtcNow - con.LastUsedAt > ConnectionIdleTimeout) return true;
        if (ping && !await con.PingAsync()) return true;
        return false;
    }

    private async Task Evict(Connection con) {
        await _allLock.WaitAsync();
        try {
            _all.Remove(con);
        }
        finally {
            _allLock.Release();
        }

        await con.Disconnect();
    }

    private async Task<Connection> CreateConnection(CancellationToken ct = default) {
        var con = await _factory.Create(this);
        await _allLock.WaitAsync(ct);
        try {
            _all.Add(con);
        }
        finally {
            _allLock.Release();
        }

        return con;
    }

    private async Task RunMaintenanceLoop(CancellationToken ct) {
        using var timer = new PeriodicTimer(MaintenanceInterval);
        while (!ct.IsCancellationRequested) {
            try {
                await timer.WaitForNextTickAsync(ct);
                await RunMaintenance();
            }
            catch (OperationCanceledException) {
                break;
            }
        }
    }

    private async Task RunMaintenance() {
        var toEvict = new List<Connection>();

        while (_queue.Reader.TryRead(out var con)) {
            if (await ShouldEvict(con, ping: true))
                toEvict.Add(con);
            else
                _queue.Writer.TryWrite(con);
        }

        foreach (var con in toEvict) {
            await Evict(con);
        }

        await _allLock.WaitAsync();
        int current;
        try {
            current = _all.Count;
        }
        finally {
            _allLock.Release();
        }

        var needed = MinSize - current;
        for (var i = 0; i < needed; i++) {
            bool acquired = await _semaphore.WaitAsync(TimeSpan.Zero);
            if (!acquired) break;
            try {
                var fresh = await CreateConnection();
                _queue.Writer.TryWrite(fresh);
                _semaphore.Release();
            }
            catch {
                _semaphore.Release();
            }
        }
    }

    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _state, (int)PoolState.Disposed) == (int)PoolState.Disposed)
            return;

        await _cts.CancelAsync();

        try {
            if (_maintenance != null) await _maintenance;
        }
        catch (OperationCanceledException) { }

        while (_queue.Reader.TryRead(out _)) { }

        await _allLock.WaitAsync();
        try {
            foreach (var con in _all) await con.Disconnect();
            _all.Clear();
        }
        finally {
            _allLock.Release();
        }

        _semaphore.Dispose();
        _allLock.Dispose();
        _cts.Dispose();
    }
}