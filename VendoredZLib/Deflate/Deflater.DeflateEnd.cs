#nullable disable
// Original code and comments Copyright (C) 1995-2024 Jean-loup Gailly and Mark Adler
// Managed C#/.NET code Copyright (C) 2022-2024 Magnus Montin

using System.Buffers;

namespace VendoredZLib.Deflate;

internal static partial class Deflater
{
    internal static int DeflateEnd(ref ZStream strm)
    {
        if (DeflateStateCheck(ref strm))
            return ZStreamError;

        var s = strm.DeflateState;
        var status = s.Status;

        ReturnBuffers(s);
        SObjectPool.Return(s);
        strm.DeflateState = null;

        return status == BusyState ? ZDataError : ZOk;
    }

    /// <summary>
    ///     Returns the pooled buffers owned by <paramref name="s" /> and clears the references so a
    ///     later initialization cannot return the same arrays twice.
    /// </summary>
    /// <param name="s">The state whose rented buffers are released.</param>
    internal static void ReturnBuffers(DeflateState s)
    {
        if (s.Window != null)
        {
            ArrayPool<byte>.Shared.Return(s.Window);
            s.Window = null;
        }

        if (s.Prev != null)
        {
            ArrayPool<ushort>.Shared.Return(s.Prev);
            s.Prev = null;
        }

        if (s.Head != null)
        {
            ArrayPool<ushort>.Shared.Return(s.Head);
            s.Head = null;
        }

        if (s.PendingBuf != null)
        {
            ArrayPool<byte>.Shared.Return(s.PendingBuf);
            s.PendingBuf = null;
        }
    }
}