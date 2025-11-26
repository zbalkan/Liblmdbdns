namespace Liblmdbdns
{
    public enum RecordType
    {
        A,
        AAAA,
        CNAME,
        MX,
        TXT,
        SOA,
        NS,
        PTR,
        SRV,
        CAA,

        // Meta-types for queries
        ANY,

        AXFR
    }
}