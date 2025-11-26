namespace Liblmdbdns
{
    /// <summary>
    /// Represents a DNS Resource Record.
    /// </summary>
    public class DnsRecord
    {
        /// <summary>
        /// The fully qualified domain name of the record.
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// The record type (e.g., A, MX, CNAME).
        /// </summary>
        public RecordType Type { get; set; }

        /// <summary>
        /// The time-to-live of the record in seconds.
        /// </summary>
        public int Ttl { get; set; }

        /// <summary>
        /// The content/data of the record (e.g., an IP address for an A record).
        /// </summary>
        public string Content { get; set; }

        /// <summary>
        /// The priority of the record, used for MX and SRV records. Null for other types.
        /// </summary>
        public int? Priority { get; set; }

        /// <summary>
        /// The domain ID this record belongs to.
        /// </summary>
        public int DomainId { get; set; }

        public override string ToString()
        {
            if (Priority.HasValue)
            {
                return $"{Name} {Ttl} IN {Type} {Priority} {Content}";
            }
            return $"{Name} {Ttl} IN {Type} {Content}";
        }
    }
}