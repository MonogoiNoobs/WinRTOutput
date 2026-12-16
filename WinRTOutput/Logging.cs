using System.Runtime.InteropServices;

namespace WinRTOutput;

// Long-lived LPCWSTR strings for the host (plugin name, file filters,
// configuration text). Marshal.StringToHGlobalUni would do the same job,
// but AllocHGlobal is a legacy allocator that Microsoft reserves for
// Win32 APIs that specifically require it, so this stays on NativeMemory.
// The caller owns the returned pointer and must pass it to Free.
internal static unsafe class StringPointer
{
	internal static nint Alloc(string text)
	{
		var result = (nint)NativeMemory.Alloc((nuint)(sizeof(char) * (text.Length + 1)));
		fixed (char* source = text)
		{
			NativeMemory.Copy(source, (char*)result, (nuint)text.Length * sizeof(char));
		}

		((char*)result)[text.Length] = '\0';
		return result;
	}
	internal static void Free(nint pointer) => NativeMemory.Free((void*)pointer);
}

internal sealed unsafe class Logging(nint pointer)
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	private readonly ref struct Logger
	{
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Log;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Info;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Warn;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Error;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Verbose;
	}
	private Logger* LoggerPtr { get; } = (Logger*)pointer;

	// logger2.h: log output is limited to 1024 characters. Truncate here
	// so a long exception string is cut at a known boundary instead of
	// relying on the host to clip it. At most 1025 chars, so the buffer
	// lives on the stack and nothing is allocated per message.
	private const int MaxMessageLength = 1024;

	private void Emit(delegate* unmanaged[Stdcall]<Logger*, nint, void> write, string message)
	{
		var length = Math.Min(message.Length, MaxMessageLength);
		if (length == MaxMessageLength && char.IsHighSurrogate(message[length - 1]))
		{
			--length;
		}

		Span<char> buffer = stackalloc char[length + 1];
		message.AsSpan(0, length).CopyTo(buffer);
		buffer[length] = '\0';
		fixed (char* messagePtr = buffer)
		{
			write(LoggerPtr, (nint)messagePtr);
		}
	}

	internal void Log(string message) => Emit(LoggerPtr->Log, message);
	internal void Info(string message) => Emit(LoggerPtr->Info, message);
	internal void Warn(string message) => Emit(LoggerPtr->Warn, message);
	internal void Error(string message) => Emit(LoggerPtr->Error, message);
	internal void Verbose(string message) => Emit(LoggerPtr->Verbose, message);
}
