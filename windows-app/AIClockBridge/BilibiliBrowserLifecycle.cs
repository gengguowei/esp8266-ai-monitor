namespace AIClockBridge;

/// <summary>
/// Single-threaded (UI-thread) lifecycle coordinator for the on-demand
/// Bilibili WebView2 browser. Keeps the browser alive while visible or while
/// any async operation holds a lease, parks it immediately when idle, and
/// disposes it after a short grace window while serializing teardown/recreation
/// so userDataFolder locks never collide.
/// </summary>
sealed class BilibiliBrowserLifecycle<TBrowser> : IDisposable where TBrowser : class
{
    readonly Func<Task<TBrowser>> _createAsync;
    readonly Action<TBrowser> _parkIdle;
    readonly Func<TBrowser, Task> _destroyAsync;
    readonly Action<Action> _scheduleIdle;
    readonly Action _cancelIdle;

    TBrowser _browser;
    Task<TBrowser> _initializing;
    bool _initActive;
    Task _exiting;
    bool _windowVisible;
    int _activeLeases;
    bool _idleScheduled;
    bool _disposed;

    public BilibiliBrowserLifecycle(
        Func<Task<TBrowser>> createAsync,
        Action<TBrowser> parkIdle,
        Func<TBrowser, Task> destroyAsync,
        Action<Action> scheduleIdle,
        Action cancelIdle)
    {
        _createAsync = createAsync ?? throw new ArgumentNullException(nameof(createAsync));
        _parkIdle = parkIdle ?? (_ => { });
        _destroyAsync = destroyAsync ?? throw new ArgumentNullException(nameof(destroyAsync));
        _scheduleIdle = scheduleIdle ?? throw new ArgumentNullException(nameof(scheduleIdle));
        _cancelIdle = cancelIdle ?? throw new ArgumentNullException(nameof(cancelIdle));
    }

    public bool HasBrowser => _browser != null;
    public bool IsInitializing => _initActive || _initializing != null;
    public bool IsWindowVisible => _windowVisible;
    public int ActiveLeases => _activeLeases;
    public bool IsInUse => _windowVisible || _activeLeases > 0 || IsInitializing;
    public bool IsIdleScheduled => _idleScheduled;

    public IDisposable AcquireLease()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(BilibiliBrowserLifecycle<TBrowser>));
        _activeLeases++;
        CancelIdleCore();
        return new Lease(this);
    }

    public void SetWindowVisible(bool visible)
    {
        if (_disposed) return;
        _windowVisible = visible;
        if (visible)
        {
            CancelIdleCore();
        }
        else if (!IsInUse && _browser != null)
        {
            ParkAndScheduleIdle();
        }
    }

    public Task<TBrowser> EnsureBrowserAsync()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(BilibiliBrowserLifecycle<TBrowser>));
        CancelIdleCore();
        if (_browser != null) return Task.FromResult(_browser);
        if (_initializing != null) return _initializing;
        var task = InitializeCoreAsync();
        if (!task.IsCompleted) _initializing = task;
        return task;
    }

    public void OnIdleTimeout()
    {
        _idleScheduled = false;
        if (_disposed || IsInUse || _browser == null) return;
        var target = _browser;
        _browser = null;
        _exiting = DestroySafely(target);
    }

    /// <summary>
    /// Drops a crashed/broken browser instance immediately so the next request
    /// recreates a clean WebView2 environment instead of staying wedged.
    /// </summary>
    public void InvalidateBrowser(TBrowser broken = null)
    {
        if (_browser == null) return;
        if (broken != null && !ReferenceEquals(_browser, broken)) return;
        CancelIdleCore();
        var target = _browser;
        _browser = null;
        _exiting = DestroySafely(target);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelIdleCore();
        if (_browser != null)
        {
            var target = _browser;
            _browser = null;
            _exiting = DestroySafely(target);
        }
    }

    async Task<TBrowser> InitializeCoreAsync()
    {
        _initActive = true;
        try
        {
            var exiting = _exiting;
            if (exiting != null)
            {
                try { await exiting; } catch { }
                if (ReferenceEquals(_exiting, exiting)) _exiting = null;
            }
            if (_disposed) throw new ObjectDisposedException(nameof(BilibiliBrowserLifecycle<TBrowser>));

            var created = await _createAsync();
            if (_disposed)
            {
                _exiting = DestroySafely(created);
                throw new ObjectDisposedException(nameof(BilibiliBrowserLifecycle<TBrowser>));
            }
            _browser = created;
            return created;
        }
        finally
        {
            _initActive = false;
            _initializing = null;
            if (!_disposed && !IsInUse && _browser != null)
                ParkAndScheduleIdle();
        }
    }

    void ReleaseLease()
    {
        if (_activeLeases > 0) _activeLeases--;
        if (!_disposed && !IsInUse && _browser != null)
            ParkAndScheduleIdle();
    }

    void ParkAndScheduleIdle()
    {
        if (_browser == null || _disposed) return;
        try { _parkIdle(_browser); } catch { }
        CancelIdleCore();
        _idleScheduled = true;
        _scheduleIdle(OnIdleTimeout);
    }

    void CancelIdleCore()
    {
        if (!_idleScheduled) return;
        _idleScheduled = false;
        _cancelIdle();
    }

    Task DestroySafely(TBrowser target)
    {
        try { return _destroyAsync(target) ?? Task.CompletedTask; }
        catch { return Task.CompletedTask; }
    }

    sealed class Lease : IDisposable
    {
        BilibiliBrowserLifecycle<TBrowser> _owner;
        public Lease(BilibiliBrowserLifecycle<TBrowser> owner) => _owner = owner;
        public void Dispose()
        {
            var owner = _owner;
            if (owner == null) return;
            _owner = null;
            owner.ReleaseLease();
        }
    }
}
