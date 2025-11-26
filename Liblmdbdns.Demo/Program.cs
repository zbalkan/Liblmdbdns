using Liblmdbdns;

namespace Liblmdbdns.Demo;
internal class Program
{
    private static readonly string DbPath = Path.Combine(Path.GetTempPath(), $"LmdbDnsDemo_{Path.GetRandomFileName()}");

    public static void Main(string[] args)
    {
        // This structure guarantees cleanup even if the demo fails.
        try
        {
            using (var repo = new DnsRepository(DbPath))
            {
                Console.WriteLine("Populating database using DnsRepository...");
                CreateSampleDatabase(repo);
                Console.WriteLine("Database populated successfully.");
            }

            // --- Step 2: Read from the database using a new repository instance ---
            using (var repo = new DnsRepository(DbPath, readOnly: true))
            {
                Console.WriteLine("\n--- Querying Database ---");

                Console.WriteLine("\n1. Querying for A record for 'www.example.com':");
                var record = repo.GetRecord("www.example.com", RecordType.A);
                Console.WriteLine(record != null ? $"   > Found: {record}" : "   > Not Found.");

                Console.WriteLine("\n2. Querying for all MX records for 'example.com':");
                var records = repo.GetRecords("example.com", RecordType.MX);
                foreach (var mx in records)
                {
                    Console.WriteLine($"   > Found: {mx}");
                }

                Console.WriteLine("\n3. Querying for ANY record for 'example.com' (should be empty):");
                var anyRecords = repo.GetRecords("example.com", RecordType.ANY);
                Console.WriteLine(anyRecords.Any() ? "   > ERROR: ANY query returned data." : "   > Success: ANY query correctly returned no data.");

                Console.WriteLine("\n4. Performing AXFR (Zone Transfer) for 'example.com':");
                var zoneRecords = repo.GetZone("example.com");
                int recordCount = 0;
                foreach (var zoneRecord in zoneRecords)
                {
                    Console.WriteLine($"   > {zoneRecord}");
                    recordCount++;
                }
                Console.WriteLine($"   > AXFR complete. Found {recordCount} records in the zone.");
            }
        }
        finally
        {
            Console.WriteLine("\n--- Demo finished. Cleaning up temporary files. ---");
            // Force GC to ensure all unmanaged LMDB handles are released.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (Directory.Exists(DbPath))
            {
                Directory.Delete(DbPath, true);
                Console.WriteLine("Cleanup successful.");
            }
        }
    }

    /// <summary>
    /// Populates the database with a rich set of DNS records using a single write transaction.
    /// </summary>
    private static void CreateSampleDatabase(DnsRepository repo)
    {
        const int domainId = 42;
        const string zoneName = "example.com";

        repo.AddSoaRecord(new DnsRecord { Name = zoneName, Type = RecordType.SOA, DomainId = domainId, Ttl = 3600, Content = "ns1.example.com. hostmaster.example.com. 2025112601 3600 600 604800 3600" });
        repo.AddRecord(new DnsRecord { Name = "www.example.com", Type = RecordType.A, DomainId = domainId, Ttl = 300, Content = "192.0.2.1" });
        repo.AddRecord(new DnsRecord { Name = zoneName, Type = RecordType.MX, DomainId = domainId, Ttl = 1800, Priority = 10, Content = "mail1.example.com." });
        repo.AddRecord(new DnsRecord { Name = zoneName, Type = RecordType.MX, DomainId = domainId, Ttl = 1800, Priority = 20, Content = "mail2.example.com." });
    }

}

