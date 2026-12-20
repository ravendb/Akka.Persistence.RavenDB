using Akka.Persistence.RavenDb;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Akka.Persistence.RavenDb
{
    public static class StorageFormatExtensions
    {
        private const int SequenceNrDigits = 19; // long
        private static readonly string _LeadingZerosFormat = new string('0', SequenceNrDigits);

        // Matches only the sequence number after a persistence ID prefix, so a prefix search skips nested persistence IDs
        internal static readonly string SequenceNrMatch = new string('?', SequenceNrDigits);

        public static string ToLeadingZerosFormat(this long number) => number.ToString(_LeadingZerosFormat);
    }
}
