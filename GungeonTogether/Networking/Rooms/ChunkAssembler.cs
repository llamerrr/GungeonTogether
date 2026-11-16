using System;
using System.Collections.Generic;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Splits a large payload into chunks and reassembles it on the other side. Pure logic
    /// (no Unity) so it can be unit tested. Tolerates duplicates, a new transfer starting
    /// before the old one finished, and late chunks of an already-completed transfer.
    /// </summary>
    public class ChunkAssembler
    {
        public const int MaxChunks = 4096; // hard cap so a bad packet can't make us allocate wildly

        private int _transferId = int.MinValue;
        private int _completedId = int.MinValue;
        private byte[][] _parts;
        private int _received;

        public static List<byte[]> Split(byte[] data, int chunkSize)
        {
            if (chunkSize <= 0) throw new ArgumentException("chunkSize must be positive");

            List<byte[]> chunks = new List<byte[]>();
            if (data == null || data.Length == 0)
            {
                chunks.Add(new byte[0]);
                return chunks;
            }

            for (int offset = 0; offset < data.Length; offset += chunkSize)
            {
                int length = Math.Min(chunkSize, data.Length - offset);
                byte[] part = new byte[length];
                Buffer.BlockCopy(data, offset, part, 0, length);
                chunks.Add(part);
            }
            return chunks;
        }

        /// <summary>Adds one chunk. Returns true (and the whole payload) when the last one arrives.</summary>
        public bool Add(int transferId, int index, int count, byte[] data, out byte[] whole)
        {
            whole = null;
            if (data == null || count <= 0 || count > MaxChunks || index < 0 || index >= count) return false;
            if (transferId == _completedId) return false; // late duplicate of a finished transfer

            if (transferId != _transferId || _parts == null || _parts.Length != count)
            {
                _transferId = transferId; // a new transfer replaces any half-finished one
                _parts = new byte[count][];
                _received = 0;
            }

            if (_parts[index] != null) return false; // duplicate chunk
            _parts[index] = data;
            _received++;
            if (_received < count) return false;

            int total = 0;
            for (int i = 0; i < _parts.Length; i++) total += _parts[i].Length;

            byte[] all = new byte[total];
            int position = 0;
            for (int i = 0; i < _parts.Length; i++)
            {
                Buffer.BlockCopy(_parts[i], 0, all, position, _parts[i].Length);
                position += _parts[i].Length;
            }

            whole = all;
            _completedId = transferId;
            _parts = null;
            _received = 0;
            return true;
        }

        public void Reset()
        {
            _parts = null;
            _received = 0;
            _transferId = int.MinValue;
            _completedId = int.MinValue;
        }
    }
}
