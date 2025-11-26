using LightningDB;
using System.Text;

namespace Liblmdbdns;

// This class is now internal. The public facade 'DnsBackend' is the intended entry point.
public class DnsTransaction : IDisposable
{
    private enum TransactionState
    { Active, Reset, Disposed }

    private readonly DnsBackendEnvironment _backendEnv;
    private readonly ReaderWriterLockSlim _lock;
    private LightningTransaction _tx;
    private int _lastReloadCount;
    private TransactionState _state;

    private LightningDatabase? _zoneDb;
    private LightningDatabase? _dataDb;
    private LightningDatabase? _extendedDataDb;

    public DnsTransaction(DnsBackendEnvironment backendEnv)
    {
        _backendEnv = backendEnv;
        _lock = _backendEnv.Lock;

        _lock.EnterReadLock();
        try
        {
            _lastReloadCount = _backendEnv.GetCurrentReloadCount();
            _tx = _backendEnv.BeginLmdbTransaction();
            _state = TransactionState.Active;
            OpenDatabases();
        }
        catch
        {
            _lock.ExitReadLock();
            _state = TransactionState.Disposed; // Mark as disposed on failure
            throw;
        }
    }

    private void OpenDatabases()
    {
        if (_state != TransactionState.Active)
            throw new InvalidOperationException("Cannot open databases on a transaction that is not active.");

        try
        {
            _zoneDb = _tx.OpenDatabase("zone", new DatabaseConfiguration { Flags = DatabaseOpenFlags.None });
            _dataDb = _tx.OpenDatabase("data", new DatabaseConfiguration { Flags = DatabaseOpenFlags.DuplicatesSort });
            _extendedDataDb = _tx.OpenDatabase("extended_data", new DatabaseConfiguration { Flags = DatabaseOpenFlags.None });
        }
        catch (LightningException ex) when (ex.StatusCode == -30798) // MDB_NOTFOUND
        {
            // This catch block is still valuable for the case where the DB is truly empty.
            throw new InvalidOperationException("One or more required DNS databases ('zone', 'data', 'extended_data') do not exist. The database must be populated by a write operation first.", ex);
        }
    }

    private void CheckAndRenew()
    {
        // Prevent use after disposal.
        ObjectDisposedException.ThrowIf(_state == TransactionState.Disposed, nameof(DnsTransaction));

        if (_backendEnv.GetCurrentReloadCount() <= _lastReloadCount)
        {
            // No environment reload needed.
            _tx.Reset();
            _state = TransactionState.Reset; // Mark state as Reset

            _tx.Renew();
            _state = TransactionState.Active; // Mark state as Active again

            OpenDatabases(); // Re-open DB handles for the renewed transaction.
            return;
        }

        // Environment reload is needed.
        _lock.ExitReadLock();
        _lock.EnterWriteLock();
        try
        {
            if (_backendEnv.GetCurrentReloadCount() > _lastReloadCount)
            {
                _tx.Dispose();
                _lastReloadCount = _backendEnv.PerformReload();
                _tx = _backendEnv.BeginLmdbTransaction();
                _state = TransactionState.Active;
                OpenDatabases();
            }
        }
        finally
        {
            _lock.ExitWriteLock();
            _lock.EnterReadLock();
        }
    }

    public IEnumerable<DnsRecord> GetRecords(string name, RecordType type)
    {
        CheckAndRenew();

        if (_dataDb == null)
            throw new InvalidOperationException("Data database handle is not valid.");

        using var cursor = _tx.CreateCursor(_dataDb);

        #region GetRecords implementation

        if (type == RecordType.ANY || type == RecordType.AXFR)
        {
            var prefixKey = KeyEncoder.GetDataDbPrefixKey(name);
            if (cursor.SetRange(prefixKey) != MDBResultCode.Success) yield break;

            do
            {
                var (_, currentKey, currentValue) = cursor.GetCurrent();
                if (!currentKey.AsSpan().StartsWith(prefixKey)) break;

                var record = ParseDataRecord(name, currentKey, currentValue);
                if (record != null) yield return record;
            } while (cursor.Next() == MDBResultCode.Success);
        }
        else
        {
            var key = KeyEncoder.GetDataDbKey(name, type);
            if (cursor.Set(key) != MDBResultCode.Success) yield break;

            do
            {
                var (_, currentKey, currentValue) = cursor.GetCurrent();
                var record = ParseDataRecord(name, currentKey, currentValue);
                if (record != null) yield return record;
            } while (cursor.NextDuplicate() == MDBResultCode.Success);
        }

        #endregion GetRecords implementation
    }

    public IEnumerable<DnsRecord> GetZone(string zoneName)
    {
        CheckAndRenew();
        var soa = GetSoaRecord(zoneName, performCheck: false);
        if (soa == null) yield break;

        yield return soa;

        #region GetZone implementation

        var zoneDomainId = soa.DomainId;
        var reversedZoneName = KeyEncoder.Reverse(zoneName.ToLowerInvariant());

        foreach (var record in GetRecords(zoneName, RecordType.AXFR))
        {
            if (record.DomainId != zoneDomainId) continue;

            var reversedRecordName = KeyEncoder.Reverse(record.Name.ToLowerInvariant());
            if (reversedRecordName.Length > reversedZoneName.Length)
            {
                var subPart = KeyEncoder.Reverse(reversedRecordName.Substring(reversedZoneName.Length + 1));
                record.Name = $"{subPart}.{zoneName}";
            }

            if (record.Type != RecordType.SOA)
            {
                yield return record;
            }
        }

        #endregion GetZone implementation
    }

    public DnsRecord? GetSoaRecord(string zoneName, bool performCheck = true)
    {
        if (performCheck) CheckAndRenew();

        if (_zoneDb == null)
            throw new InvalidOperationException("Zone database handle is not valid.");

        var key = KeyEncoder.GetZoneDbKey(zoneName);
        var (result, _, value) = _tx.Get(_zoneDb, key);

        #region GetSoaRecord implementation

        if (result != MDBResultCode.Success) return null;

        var valueStr = Encoding.UTF8.GetString(value.AsSpan());
        var parts = valueStr.Split('\t');
        if (parts.Length < 3) return null;

        return new DnsRecord
        {
            Name = zoneName,
            Type = RecordType.SOA,
            DomainId = int.Parse(parts[0]),
            Ttl = int.Parse(parts[1]),
            Content = parts[2]
        };

        #endregion GetSoaRecord implementation
    }

    private DnsRecord? ParseDataRecord(string originalName, MDBValue key, MDBValue value)
    {
        if (_extendedDataDb == null)
            throw new InvalidOperationException("Extended data database handle is not valid.");

        #region ParseDataRecord implementation

        var keyStr = Encoding.UTF8.GetString(key.AsSpan());
        var keyParts = keyStr.Split('\t');
        if (keyParts.Length != 2) return null;

        var valueStr = Encoding.UTF8.GetString(value.AsSpan());

        if (valueStr.StartsWith("REF\t"))
        {
            var refId = valueStr.Substring(4);
            var (res, _, extValue) = _tx.Get(_extendedDataDb, Encoding.UTF8.GetBytes(refId));
            if (res != MDBResultCode.Success) return null;
            valueStr = Encoding.UTF8.GetString(extValue.AsSpan());
        }

        var valParts = valueStr.Split('\t');
        if (valParts.Length != 3) return null;

        if (!Enum.TryParse<RecordType>(keyParts[1], true, out var recordType))
            return null;

        var record = new DnsRecord
        {
            Name = originalName,
            Type = recordType,
            DomainId = int.Parse(valParts[0]),
            Ttl = int.Parse(valParts[1]),
            Content = valParts[2]
        };

        if (record.Type == RecordType.MX || record.Type == RecordType.SRV)
        {
            var contentParts = record.Content.Split(' ', 2);
            if (contentParts.Length == 2 && int.TryParse(contentParts[0], out var priority))
            {
                record.Priority = priority;
                record.Content = contentParts[1];
            }
        }

        return record;

        #endregion ParseDataRecord implementation
    }

    public void Dispose()
    {
        if (_state == TransactionState.Disposed) return;

        _tx.Dispose();
        _lock.ExitReadLock();
        _state = TransactionState.Disposed;
        GC.SuppressFinalize(this);
    }
}