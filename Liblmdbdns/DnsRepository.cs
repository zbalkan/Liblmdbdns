using LightningDB;
using System.Text;

namespace Liblmdbdns;

/// <summary>
/// Implements the Repository Pattern for accessing and managing a DNS database stored in LMDB.
/// This class encapsulates all data access logic and manages the database environment lifecycle.
/// </summary>
public class DnsRepository : IDisposable
{
    private readonly LightningEnvironment _env;
    private bool _disposed = false;

    /// <summary>
    /// Initializes a new instance of the DnsRepository and opens the database environment.
    /// </summary>
    /// <param name="path">The file path to the LMDB database environment.</param>
    /// <param name="readOnly">If true, opens the database in read-only mode. Write operations will fail.</param>
    public DnsRepository(string path, bool readOnly = false)
    {
        try
        {
            if (!readOnly)
            {
                Directory.CreateDirectory(path);
            }

            _env = new LightningEnvironment(path)
            {
                MaxDatabases = 5,
                MapSize = 1024 * 1024 * 50 // 50MB default map size
            };

            var flags = readOnly ? (EnvironmentOpenFlags.ReadOnly | EnvironmentOpenFlags.NoLock) : EnvironmentOpenFlags.None;
            _env.Open(flags);
        }
        catch (Exception ex)
        {
            _env?.Dispose();
            _disposed = true;
            throw new InvalidOperationException($"Failed to initialize DNS repository at path '{path}'.", ex);
        }
    }

    #region Read Operations

    /// <summary>
    /// Retrieves all DNS records matching a specific name and type.
    /// </summary>
    public IEnumerable<DnsRecord> GetRecords(string name, RecordType type)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(DnsRepository));

        if (type == RecordType.ANY)
        {
            // Return an empty list immediately. Do not process the query.
            return Enumerable.Empty<DnsRecord>();
        }

        using var tx = _env.BeginTransaction(TransactionBeginFlags.ReadOnly);
        using var dataDb = tx.OpenDatabase("data", new DatabaseConfiguration { Flags = DatabaseOpenFlags.DuplicatesSort });
        using var cursor = tx.CreateCursor(dataDb);

        var key = KeyEncoder.GetDataDbKey(name, type);
        var results = new List<DnsRecord>();

        if (cursor.Set(key) == MDBResultCode.Success)
        {
            do
            {
                var (_, currentKey, currentValue) = cursor.GetCurrent();
                var record = ParseDataRecord(name, currentKey, currentValue, tx);
                if (record != null)
                {
                    results.Add(record);
                }
            } while (cursor.NextDuplicate() == MDBResultCode.Success);
        }
        return results;
    }

    /// <summary>
    /// Retrieves a single DNS record, or null if not found.
    /// </summary>
    public DnsRecord? GetRecord(string name, RecordType type)
    {
        return GetRecords(name, type).FirstOrDefault();
    }

    /// <summary>
    /// Performs a full zone transfer (AXFR) for the specified zone name.
    /// It returns all records belonging to that zone, starting with the SOA record.
    /// </summary>
    /// <param name="zoneName">The name of the zone to transfer (e.g., "example.com").</param>
    /// <returns>An enumerable of all DNS records within the zone.</returns>
    public IEnumerable<DnsRecord> GetZone(string zoneName)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(DnsRepository));

        using var tx = _env.BeginTransaction(TransactionBeginFlags.ReadOnly);

        // Step 1: Fetch the SOA record to get the zone's domain_id.
        var soaRecord = GetSoaRecordInternal(tx, zoneName);
        if (soaRecord == null)
        {
            // If there's no SOA, the zone doesn't exist. Return empty.
            yield break;
        }

        // The first record in an AXFR is always the SOA.
        yield return soaRecord;

        var zoneDomainId = soaRecord.DomainId;
        var results = new List<DnsRecord>();

        // Step 2: Perform a range scan for all records in the zone.
        using var dataDb = tx.OpenDatabase("data", new DatabaseConfiguration { Flags = DatabaseOpenFlags.DuplicatesSort });
        using var cursor = tx.CreateCursor(dataDb);

        var prefixKey = KeyEncoder.GetDataDbPrefixKey(zoneName);
        if (cursor.SetRange(prefixKey) == MDBResultCode.Success)
        {
            do
            {
                var (_, currentKey, currentValue) = cursor.GetCurrent();
                var currentKeySpan = currentKey.AsSpan();

                // Check if we've iterated past the records for this zone.
                if (!currentKeySpan.StartsWith(prefixKey))
                {
                    break;
                }

                var record = ParseDataRecord(zoneName, currentKey, currentValue, tx);
                if (record == null) continue;

                // Step 3: Filter by domain_id.
                if (record.DomainId != zoneDomainId)
                {
                    continue;
                }

                // Step 4: Reconstruct the original subdomain name.
                // The 'originalName' passed to ParseDataRecord is the zone name.
                // We need to fix it for subdomains.
                var keyStr = Encoding.UTF8.GetString(currentKeySpan);
                var keyParts = keyStr.Split('\t');
                var reversedRecordName = keyParts[0];
                var reversedZoneName = KeyEncoder.Reverse(zoneName.ToLowerInvariant());

                if (reversedRecordName.Length > reversedZoneName.Length)
                {
                    // This is a subdomain. Reconstruct its FQDN.
                    // e.g., reversedRecordName = "moc.elpmaxe.www"
                    //       reversedZoneName   = "moc.elpmaxe"
                    //       subPart            = ".www"
                    //       reversed subPart   = "www."
                    //       final name         = "www." + "example.com"
                    var subPart = reversedRecordName.Substring(reversedZoneName.Length);
                    var reversedSubPart = KeyEncoder.Reverse(subPart);
                    record.Name = reversedSubPart + zoneName;
                }
                else
                {
                    // This record is for the zone apex.
                    record.Name = zoneName;
                }

                // Don't yield the SOA record a second time.
                if (record.Type != RecordType.SOA)
                {
                    yield return record;
                }
            } while (cursor.Next() == MDBResultCode.Success);
        }
    }

    /// <summary>
    /// Internal version of GetSoaRecord that operates on an existing transaction.
    /// </summary>
    private DnsRecord? GetSoaRecordInternal(LightningTransaction tx, string zoneName)
    {
        using var zoneDb = tx.OpenDatabase("zone");
        var key = KeyEncoder.GetZoneDbKey(zoneName);
        var (result, _, value) = tx.Get(zoneDb, key);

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
    }

    #endregion Read Operations

    #region Write Operations

    /// <summary>
    /// Adds or updates a DNS record in the database.
    /// </summary>
    public void AddRecord(DnsRecord record)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(DnsRepository));

        using var tx = _env.BeginTransaction();
        var dataDb = tx.OpenDatabase("data", new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create | DatabaseOpenFlags.DuplicatesSort });

        string value;
        if (record.Type == RecordType.MX || record.Type == RecordType.SRV)
            value = $"{record.DomainId}\t{record.Ttl}\t{record.Priority} {record.Content}";
        else
            value = $"{record.DomainId}\t{record.Ttl}\t{record.Content}";

        var key = KeyEncoder.GetDataDbKey(record.Name, record.Type);
        tx.Put(dataDb, key, Encoding.UTF8.GetBytes(value));
        tx.Commit();
    }

    /// <summary>
    /// Adds or updates the SOA record for a zone.
    /// </summary>
    public void AddSoaRecord(DnsRecord soaRecord)
    {
        if (soaRecord.Type != RecordType.SOA) throw new ArgumentException("Record must be of type SOA.", nameof(soaRecord));

        using var tx = _env.BeginTransaction();
        var zoneDb = tx.OpenDatabase("zone", new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create });
        var dataDb = tx.OpenDatabase("data", new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create | DatabaseOpenFlags.DuplicatesSort });

        var zoneValue = $"{soaRecord.DomainId}\t{soaRecord.Ttl}\t{soaRecord.Content}";
        tx.Put(zoneDb, KeyEncoder.GetZoneDbKey(soaRecord.Name), Encoding.UTF8.GetBytes(zoneValue));
        tx.Put(dataDb, KeyEncoder.GetDataDbKey(soaRecord.Name, RecordType.SOA), Encoding.UTF8.GetBytes(zoneValue));
        tx.Commit();
    }

    #endregion Write Operations

    #region Private Helpers

    /// <summary>
    /// Parses the raw key/value data from LMDB into a DnsRecord object.
    /// </summary>
    private DnsRecord? ParseDataRecord(string originalName, MDBValue key, MDBValue value, LightningTransaction tx)
    {
        var keyStr = Encoding.UTF8.GetString(key.AsSpan());
        var keyParts = keyStr.Split('\t');
        if (keyParts.Length != 2) return null;

        var valueStr = Encoding.UTF8.GetString(value.AsSpan());

        if (valueStr.StartsWith("REF\t"))
        {
            // Handle indirection for large records
            var refId = valueStr.Substring(4);
            using var extDb = tx.OpenDatabase("extended_data");
            var (res, _, extValue) = tx.Get(extDb, Encoding.UTF8.GetBytes(refId));
            if (res != MDBResultCode.Success) return null;
            valueStr = Encoding.UTF8.GetString(extValue.AsSpan());
        }

        var valParts = valueStr.Split('\t');
        if (valParts.Length != 3) return null;

        if (!Enum.TryParse<RecordType>(keyParts[1], true, out var recordType)) return null;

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
    }

    #endregion Private Helpers

    public void Dispose()
    {
        if (_disposed) return;
        _env?.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}