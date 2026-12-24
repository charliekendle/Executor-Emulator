using System.Runtime.InteropServices;
using System.Text;

namespace Emulator.Luau;

/// <summary>
/// Converts a string to a NUL-terminated UTF-8 pointer for the duration of a scope.
/// </summary>
/// <remarks>
/// Field access (<c>GetField</c>, <c>SetField</c>, …) is the single hottest managed
/// operation in the emulator, so this must not allocate. It bump-allocates from a
/// per-thread scratch block and rewinds on dispose, which keeps nested scopes correct
/// - <c>GetField</c> inside a host function that is itself inside <c>GetField</c> is
/// ordinary here. Strings that do not fit the scratch block fall back to the native
/// allocator.
/// </remarks>
internal unsafe ref struct Utf8Buffer
{
    private const int ScratchSize = 16 * 1024;

    [ThreadStatic]
    private static IntPtr _scratch;

    [ThreadStatic]
    private static int _cursor;

    private readonly int _restoreCursor;
    private readonly bool _heap;

    public byte* Pointer { get; }

    public Utf8Buffer(string value)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length) + 1;

        if (_scratch == IntPtr.Zero)
        {
            _scratch = (IntPtr)NativeMemory.Alloc(ScratchSize);
            _cursor = 0;
        }

        if (maxBytes <= ScratchSize - _cursor)
        {
            _restoreCursor = _cursor;
            _heap = false;
            Pointer = (byte*)_scratch + _cursor;

            int written = Encoding.UTF8.GetBytes(value, new Span<byte>(Pointer, maxBytes - 1));
            Pointer[written] = 0;

            // Keep the next allocation pointer-aligned; the VM only ever reads bytes,
            // but misaligned bump allocation makes profiling output confusing.
            _cursor += (written + 1 + 7) & ~7;
        }
        else
        {
            _restoreCursor = -1;
            _heap = true;
            Pointer = (byte*)NativeMemory.Alloc((nuint)maxBytes);

            int written = Encoding.UTF8.GetBytes(value, new Span<byte>(Pointer, maxBytes - 1));
            Pointer[written] = 0;
        }
    }

    public void Dispose()
    {
        if (_heap)
            NativeMemory.Free(Pointer);
        else
            _cursor = _restoreCursor;
    }
}
