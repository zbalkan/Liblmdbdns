using LightningDB;

namespace Liblmdbdns;

/// <summary>
/// Manages the LMDB environment for the DNS backend. This class provides low-level control
/// over the database environment and transaction creation. For simpler use cases, consider
/// using the DnsBackend facade.
/// </summary>
public class DnsBackendEnvironment : IDisposable
{
    private enum EnvironmentState
    { Closed, Open, Disposed }

    private readonly string _path;
    private readonly bool _isReadOnly;
    private LightningEnvironment? _env;
    private volatile int _reloadCount;
    private EnvironmentState _state = EnvironmentState.Closed;
    private bool _isDisposed = false;

    /// <summary>
    /// A lock to coordinate access to the environment, especially during reloads.
    /// It is exposed as internal for use by DnsTransaction.
    /// </summary>
    internal readonly ReaderWriterLockSlim Lock = new();

    /// <summary>
    /// Initializes a new instance of the DnsBackendEnvironment.
    /// The environment is not opened until Open() is called.
    /// </summary>
    /// <param name="path">The file path to the LMDB database environment.</param>
    /// <param name="readOnly">If true, the environment is opened in read-only mode for higher performance and safety.</param>
    public DnsBackendEnvironment(string path, bool readOnly = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentNullException(nameof(path), "Database path cannot be null or empty.");

        _path = path;
        _isReadOnly = readOnly;
        _env = new LightningEnvironment(_path);
    }

    /// <summary>
    /// Finalizer to act as a safeguard in case Dispose is not called.
    /// </summary>
    ~DnsBackendEnvironment()
    {
        Dispose(false);
    }

    /// <summary>
    /// Opens the LMDB environment. This method must be called before any transactions can be created.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if the environment is already open or has been disposed.</exception>
    public void Open()
    {
        if (_state != EnvironmentState.Closed)
            throw new InvalidOperationException($"Cannot open environment. Current state: {_state}");

        Lock.EnterWriteLock();
        try
        {
            if (_env == null)
                throw new InvalidOperationException("Environment object was not created. The instance may be in a corrupt state.");

            _env.MaxDatabases = 5; // Default to 5 to allow for future DNSSEC dbs
            var flags = _isReadOnly ? (EnvironmentOpenFlags.ReadOnly | EnvironmentOpenFlags.NoLock) : EnvironmentOpenFlags.None;
            _env.Open(flags);
            _state = EnvironmentState.Open;
        }
        catch (Exception)
        {
            _env?.Dispose();
            _state = EnvironmentState.Disposed;
            _isDisposed = true;
            throw;
        }
        finally
        {
            Lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Signals that the database should be reloaded on the next transaction.
    /// This is useful if the underlying database file has been updated by an external process.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if the environment is not open.</exception>
    public void Reload()
    {
        if (_state != EnvironmentState.Open)
            throw new InvalidOperationException($"Cannot signal a reload on an environment that is not open. Current state: {_state}");

        Interlocked.Increment(ref _reloadCount);
    }

    /// <summary>
    /// Begins a new read-only transaction for querying the database.
    /// </summary>
    /// <returns>A new DnsTransaction for performing read operations.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the environment is not open.</exception>
    public DnsTransaction BeginReadOnlyTransaction()
    {
        if (_state != EnvironmentState.Open)
            throw new InvalidOperationException($"Cannot begin a transaction on an environment that is not open. Current state: {_state}");

        return new DnsTransaction(this);
    }

    /// <summary>
    /// Begins a new write transaction. This will fail if the environment was opened as read-only.
    /// </summary>
    /// <returns>A new LightningTransaction for performing write operations.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the environment is not open or is read-only.</exception>
    public LightningTransaction BeginWriteTransaction()
    {
        if (_isReadOnly)
            throw new InvalidOperationException("Cannot begin a write transaction on a read-only environment.");
        if (_state != EnvironmentState.Open || _env == null)
            throw new InvalidOperationException("Environment is not open or has been disposed.");

        return _env.BeginTransaction();
    }

    internal LightningTransaction BeginLmdbTransaction()
    {
        if (_state != EnvironmentState.Open || _env == null)
            throw new InvalidOperationException("Environment is not open or has been disposed.");

        return _env.BeginTransaction(TransactionBeginFlags.ReadOnly);
    }

    internal int PerformReload()
    {
        if (_state != EnvironmentState.Open)
            throw new InvalidOperationException("Cannot perform a reload on an environment that is not open.");

        _env?.Dispose();

        try
        {
            _env = new LightningEnvironment(_path)
            {
                MaxDatabases = 5
            };
            var flags = _isReadOnly ? (EnvironmentOpenFlags.ReadOnly | EnvironmentOpenFlags.NoLock) : EnvironmentOpenFlags.None;
            _env.Open(flags);
            return _reloadCount;
        }
        catch (Exception)
        {
            _env?.Dispose();
            _state = EnvironmentState.Disposed;
            _isDisposed = true;
            throw;
        }
    }

    internal int GetCurrentReloadCount() => _reloadCount;

    /// <summary>
    /// Disposes the environment and releases all associated resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The core disposal logic.
    /// </summary>
    /// <param name="disposing">True if called from Dispose(), false if called from the finalizer.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed)
        {
            return;
        }

        if (disposing)
        {
            // Clean up managed resources.
            Lock.EnterWriteLock();
            try
            {
                _env?.Dispose();
                _env = null;
            }
            finally
            {
                Lock.ExitWriteLock();
            }
            Lock.Dispose();
        }

        // Clean up unmanaged resources (handled by _env.Dispose()).

        _isDisposed = true;
        _state = EnvironmentState.Disposed;
    }
}