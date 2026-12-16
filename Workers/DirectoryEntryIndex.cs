namespace NetImage.Workers
{
    /// <summary>
    /// Immutable snapshot of the byte offsets in one directory chain. Created once per directory scan and discarded
    /// with it, so LFN lookup can move between neighbouring entries in constant time without a persistent cache.
    /// </summary>
    internal sealed class DirectoryEntryIndex
    {
        private readonly int[] _offsets;
        private readonly Dictionary<int, int> _indexByOffset;

        public DirectoryEntryIndex(IEnumerable<int> offsets)
        {
            _offsets = offsets.ToArray();
            _indexByOffset = new Dictionary<int, int>(_offsets.Length);
            for (int i = 0; i < _offsets.Length; i++)
                _indexByOffset[_offsets[i]] = i;
        }

        /// <summary>Returns the byte offset for an entry index, or -1 when the index is outside the directory.</summary>
        public int GetOffset(int entryIndex)
            => (uint)entryIndex < (uint)_offsets.Length ? _offsets[entryIndex] : -1;

        /// <summary>Returns the entry index for a byte offset, or -1 when the offset is not in this directory.</summary>
        public int GetIndex(int offset)
            => _indexByOffset.TryGetValue(offset, out var index) ? index : -1;
    }
}
