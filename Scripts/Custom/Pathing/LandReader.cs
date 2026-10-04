using System;
using System.IO;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// Reads land blocks straight from the client's map file, bypassing TileMatrix.
    ///
    /// TileMatrix caches every block it is ever asked for and never lets go, which is
    /// right for a running shard and wrong for a one-off sweep of the whole facet: the
    /// road network build and the overview map both touch every block once, and through
    /// TileMatrix that would pin roughly 90MB of land for the life of the process.
    /// </summary>
    public sealed class LandReader : IDisposable
    {
        private readonly FileStream m_Stream;
        private readonly UOPIndex m_Index;
        private readonly int m_BlockWidth, m_BlockHeight;
        private readonly byte[] m_Buffer = new byte[192];

        public LandReader(Map map)
        {
            m_BlockWidth = map.Width >> 3;
            m_BlockHeight = map.Height >> 3;

            // MapID doubles as the file index for the stock facets (Felucca 0, Trammel 1).
            var path = Core.FindDataFile("map{0}.mul", map.MapID);

            if (path != null && File.Exists(path))
            {
                m_Stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            else
            {
                path = Core.FindDataFile("map{0}LegacyMUL.uop", map.MapID);

                if (path != null && File.Exists(path))
                {
                    m_Stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    m_Index = new UOPIndex(m_Stream);
                }
            }

            if (m_Stream == null)
            {
                throw new FileNotFoundException("No map file for " + map);
            }
        }

        /// <summary>
        /// One 8x8 block, row-major: tile (x, y) within the block is index (y &lt;&lt; 3) + x.
        /// </summary>
        public bool Read(int bx, int by, short[] ids, sbyte[] zs)
        {
            if (bx < 0 || by < 0 || bx >= m_BlockWidth || by >= m_BlockHeight)
            {
                return false;
            }

            var offset = ((bx * m_BlockHeight) + by) * 196 + 4;

            if (m_Index != null)
            {
                offset = m_Index.Lookup(offset);
            }

            m_Stream.Seek(offset, SeekOrigin.Begin);

            var read = 0;

            while (read < 192)
            {
                var n = m_Stream.Read(m_Buffer, read, 192 - read);

                if (n <= 0)
                {
                    return false;
                }

                read += n;
            }

            for (var i = 0; i < 64; i++)
            {
                ids[i] = (short)(m_Buffer[i * 3] | (m_Buffer[(i * 3) + 1] << 8));
                zs[i] = (sbyte)m_Buffer[(i * 3) + 2];
            }

            return true;
        }

        public void Dispose()
        {
            if (m_Index != null)
            {
                m_Index.Close();
            }
            else
            {
                m_Stream.Close();
            }
        }
    }
}
