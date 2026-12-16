using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace WinRTOutput;

internal sealed unsafe class StringPointer : SafeHandleZeroOrMinusOneIsInvalid
{
	internal static nint DangerousAllocateStringPointer(string text)
	{
		var result = (nint)NativeMemory.AlignedAlloc((nuint)(sizeof(char) * (text.Length + 1)), 32);
		fixed (char* source = text)
		{
			NativeMemory.Copy(source, (char*)result, (nuint)text.Length * sizeof(char));
		}

		((char*)result)[text.Length] = '\0';
		return result;
	}
	internal static void DangerousFreeStringPointer(nint pointer) => NativeMemory.AlignedFree((void*)pointer);
	internal StringPointer(string text) : base(true) => handle = DangerousAllocateStringPointer(text);
	protected override bool ReleaseHandle()
	{
		DangerousFreeStringPointer(handle);
		return true;
	}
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
	// relying on the host to clip it.
	private const int MaxMessageLength = 1024;

	private unsafe void Emit(delegate* unmanaged[Stdcall]<Logger*, nint, void> write, string message)
	{
		var text = message;
		if (text.Length > MaxMessageLength)
		{
			var length = MaxMessageLength;
			if (char.IsHighSurrogate(text[length - 1]))
			{
				--length;
			}

			text = text[..length];
		}

		using var messagePtr = new StringPointer(text);
		write(LoggerPtr, messagePtr.DangerousGetHandle());
	}

	internal void Log(string message) => Emit(LoggerPtr->Log, message);
	internal void Info(string message) => Emit(LoggerPtr->Info, message);
	internal void Warn(string message) => Emit(LoggerPtr->Warn, message);
	internal void Error(string message) => Emit(LoggerPtr->Error, message);
	internal void Verbose(string message) => Emit(LoggerPtr->Verbose, message);
}
