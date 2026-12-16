using System.Globalization;
using System.IO;
using System.Text;

namespace NetImage.Utils
{
    /// <summary>
    /// Encodes and decodes FAT 8.3 short names and VFAT long-name entries. The helper owns the on-disk byte layout
    /// and the VFAT checksum so every caller uses the same representation for comparison, validation and writes.
    /// </summary>
    internal static class FatNameCodec
    {
        /// <summary>Attribute byte that marks a VFAT long-name entry.</summary>
        internal const byte LongNameAttribute = 0x0F;

        /// <summary>Maximum Unicode characters carried by one long-name entry.</summary>
        internal const int LongNameCharsPerEntry = 13;

        private const int LongNamePart1Size = 5;
        private const int LongNamePart2Size = 6;
        private const int LongNamePart3Size = 2;
        private const byte LastLongNameEntryFlag = 0x40;
        private const byte SequenceNumberMask = 0x1F;
        private const int ShortNameLength = 11;

        /// <summary>Decodes the printable ASCII 8.3 name stored in a short directory entry.</summary>
        public static string DecodeEntryName(ReadOnlySpan<byte> entry)
        {
            var namePart = DecodeNamePart(entry.Slice(0, 8)).TrimEnd(' ');
            var extPart = DecodeNamePart(entry.Slice(8, 3)).TrimEnd(' ');

            return extPart.Length == 0 ? namePart : $"{namePart}.{extPart}";
        }

        /// <summary>
        /// Encodes <paramref name="fileName"/> into the padded ASCII "name(8)+ext(3)" short alias written to disk.
        /// Unsupported characters are replaced with '_' so checksums, collisions and short-entry bytes agree.
        /// </summary>
        public static string EncodeFileName(string fileName)
        {
            SplitNameAndExtension(fileName, out var namePart, out var extPart);
            return SanitizeFatPart(namePart, 8) + SanitizeFatPart(extPart, 3);
        }

        /// <summary>Converts a padded 8.3 alias into the dotted form used for display and comparisons.</summary>
        public static string ShortPaddedToDisplay(string paddedShortName)
        {
            var namePart = paddedShortName.Substring(0, 8).TrimEnd(' ');
            var extPart = paddedShortName.Substring(8, 3).TrimEnd(' ');
            return extPart.Length == 0 ? namePart : $"{namePart}.{extPart}";
        }

        /// <summary>Returns the exact 11 bytes stored in a short directory entry for a padded 8.3 alias.</summary>
        public static byte[] EncodeShortNameBytes(string shortName)
        {
            var padded = shortName.PadRight(ShortNameLength);
            if (padded.Length > ShortNameLength)
                padded = padded.Substring(0, ShortNameLength);

            return Encoding.ASCII.GetBytes(padded);
        }

        /// <summary>Maps a raw name/extension segment to its padded ASCII FAT short representation.</summary>
        public static string SanitizeFatPart(string part, int maxLength)
        {
            var chars = new char[maxLength];
            var length = 0;

            foreach (var c in part)
            {
                if (length == maxLength)
                    break;

                chars[length++] = MapToFatChar(c);
            }

            return new string(chars, 0, length).PadRight(maxLength, ' ');
        }

        /// <summary>Upper-cases a character and maps it to a representable FAT 8.3 character.</summary>
        public static char MapToFatChar(char value)
        {
            var c = char.ToUpperInvariant(value);

            if (c is >= '0' and <= '9')
                return c;
            if (c is >= 'A' and <= 'Z')
                return c;
            if ("!#$%&'()-@^_`{}~".IndexOf(c) >= 0)
                return c;

            return '_';
        }

        /// <summary>Builds a deterministic "~n" alias from an already padded 8.3 base and extension.</summary>
        public static string BuildAliasShortName(string namePartPadded, string extPartPadded, int sequence)
        {
            var tail = "~" + sequence.ToString(CultureInfo.InvariantCulture);
            var maxBaseLength = 8 - tail.Length;
            if (maxBaseLength < 1)
                throw new IOException("Too many short-name collisions in this directory to generate a unique 8.3 alias.");

            var namePart = namePartPadded.TrimEnd(' ');
            var basePart = namePart.Substring(0, Math.Min(maxBaseLength, namePart.Length));
            return (basePart + tail).PadRight(8, ' ') + extPartPadded;
        }

        /// <summary>Produces a unique 8.3 alias that does not collide with any dotted short name in the set.</summary>
        public static string GenerateUniqueShortName(string fileName, ISet<string> takenShortNames)
        {
            var fullShortName = EncodeFileName(fileName);
            if (!takenShortNames.Contains(ShortPaddedToDisplay(fullShortName)))
                return fullShortName;

            var namePartPadded = fullShortName.Substring(0, 8);
            var extPartPadded = fullShortName.Substring(8, 3);

            for (int sequence = 1; ; sequence++)
            {
                var candidate = BuildAliasShortName(namePartPadded, extPartPadded, sequence);
                if (!takenShortNames.Contains(ShortPaddedToDisplay(candidate)))
                    return candidate;
            }
        }

        /// <summary>Returns true when a long-name entry is required to preserve the original name.</summary>
        public static bool NeedsLongNameEntry(string fileName)
        {
            SplitNameAndExtension(fileName, out var namePart, out var extPart);

            if (namePart.Length > 8 || extPart.Length > 3)
                return true;

            foreach (var c in fileName)
            {
                if (c < 0x20 || c > 0x7E || char.IsLower(c))
                    return true;
            }

            return false;
        }

        /// <summary>Computes the number of long-name entries required to hold <paramref name="fileName"/>.</summary>
        public static int GetLongNameEntryCount(string fileName)
            => (fileName.Length + LongNameCharsPerEntry - 1) / LongNameCharsPerEntry;

        /// <summary>
        /// Returns the number of long-name entries needed after comparing the requested name with its final short alias.
        /// </summary>
        public static int GetRequiredLongNameEntryCount(string fileName, string shortName)
            => NeedsLongNameEntry(fileName) ||
               !string.Equals(ShortPaddedToDisplay(shortName), fileName, StringComparison.OrdinalIgnoreCase)
                ? GetLongNameEntryCount(fileName)
                : 0;

        /// <summary>Computes the VFAT checksum that links long-name entries to their short entry.</summary>
        public static byte CalculateChecksum(ReadOnlySpan<byte> shortName)
        {
            byte checksum = 0;
            for (int i = 0; i < ShortNameLength; i++)
            {
                checksum = (byte)(((checksum & 1) << 7) + (checksum >> 1) + shortName[i]);
            }

            return checksum;
        }

        /// <summary>Returns true when an entry has the VFAT long-name attribute combination.</summary>
        public static bool IsLongNameEntry(ReadOnlySpan<byte> entry)
            => (entry[11] & LongNameAttribute) == LongNameAttribute;

        /// <summary>Returns the sequence number stored in the first byte of a long-name entry.</summary>
        public static byte GetLongNameSequenceNumber(byte firstByte)
            => (byte)(firstByte & SequenceNumberMask);

        /// <summary>Returns true when the last-long-name flag is set on a long-name entry.</summary>
        public static bool IsLastLongNameEntry(byte firstByte)
            => (firstByte & LastLongNameEntryFlag) != 0;

        /// <summary>Decodes the 13 UTF-16LE characters carried by one long-name entry.</summary>
        public static string DecodeLongNameEntry(ReadOnlySpan<byte> entry)
        {
            var result = new StringBuilder(LongNameCharsPerEntry);

            if (!AppendLongNamePart(result, entry.Slice(1, LongNamePart1Size * 2), LongNamePart1Size))
                return result.ToString();
            if (!AppendLongNamePart(result, entry.Slice(14, LongNamePart2Size * 2), LongNamePart2Size))
                return result.ToString();
            AppendLongNamePart(result, entry.Slice(28, LongNamePart3Size * 2), LongNamePart3Size);

            return result.ToString();
        }

        /// <summary>
        /// Writes one complete 32-byte long-name entry for the given ordinal. Entry numbers count outwards from the
        /// short entry, so <paramref name="entryNumber"/> equal to <paramref name="entryCount"/> carries the LAST flag.
        /// </summary>
        public static void WriteLongNameEntry(
            Span<byte> destination,
            string longName,
            int entryNumber,
            int entryCount,
            byte checksum)
        {
            destination.Clear();

            var sequenceByte = (byte)entryNumber;
            if (entryNumber == entryCount)
                sequenceByte |= LastLongNameEntryFlag;

            destination[0] = sequenceByte;
            destination[11] = LongNameAttribute;

            var charStart = (entryNumber - 1) * LongNameCharsPerEntry;
            WriteLongNamePart(destination.Slice(1, LongNamePart1Size * 2), longName, charStart, LongNamePart1Size);
            WriteLongNamePart(destination.Slice(14, LongNamePart2Size * 2), longName, charStart + LongNamePart1Size, LongNamePart2Size);
            WriteLongNamePart(
                destination.Slice(28, LongNamePart3Size * 2),
                longName,
                charStart + LongNamePart1Size + LongNamePart2Size,
                LongNamePart3Size);

            destination[13] = checksum;
        }

        private static string DecodeNamePart(ReadOnlySpan<byte> span)
        {
            var result = new StringBuilder();
            foreach (var b in span)
            {
                if (b == 0x20)
                    result.Append(' ');
                else if (b >= 0x20 && b < 0x7F)
                    result.Append((char)b);
            }

            return result.ToString();
        }

        private static void SplitNameAndExtension(string fileName, out string namePart, out string extPart)
        {
            var lastDotIndex = fileName.LastIndexOf('.');
            if (lastDotIndex > 0)
            {
                namePart = fileName.Substring(0, lastDotIndex);
                extPart = fileName.Substring(lastDotIndex + 1);
            }
            else
            {
                namePart = fileName;
                extPart = string.Empty;
            }
        }

        private static bool AppendLongNamePart(StringBuilder result, ReadOnlySpan<byte> part, int charCount)
        {
            for (int i = 0; i < charCount; i++)
            {
                ushort ch = BitConverter.ToUInt16(part.Slice(i * 2, 2));
                if (ch == 0x0000 || ch == 0xFFFF)
                    return false;

                result.Append((char)ch);
            }

            return true;
        }

        private static void WriteLongNamePart(Span<byte> destination, string longName, int charStart, int charCount)
        {
            for (int i = 0; i < charCount; i++)
            {
                var charIndex = charStart + i;
                ushort value = charIndex < longName.Length
                    ? (ushort)longName[charIndex]
                    : charIndex == longName.Length ? (ushort)0x0000 : (ushort)0xFFFF;

                destination[i * 2] = (byte)value;
                destination[(i * 2) + 1] = (byte)(value >> 8);
            }
        }
    }
}
