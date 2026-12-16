using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace WinRTOutput;

internal sealed unsafe class StringPointer : SafeHandleZeroOrMinusOneIsInvalid
{
	internal static nint DangerousAllocateStringPointer(in string text)
	{
		var result = (nint)NativeMemory.AlignedAlloc((nuint)(sizeof(char) * (text.Length + 1)), 32);
		fixed (char* source = text)
		{
			NativeMemory.Copy(source, (char*)result, (nuint)text.Length * sizeof(char));
		}

		((char*)result)[text.Length] = '\0';
		return result;
	}
	internal static void DangerousFreeStringPointer(in nint pointer) => NativeMemory.AlignedFree((void*)pointer);
	internal StringPointer(in string text) : base(true) => handle = DangerousAllocateStringPointer(in text);
	protected override bool ReleaseHandle()
	{
		DangerousFreeStringPointer(handle);
		return true;
	}
}

internal sealed unsafe class Logging(in nint pointer)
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

	private unsafe void Emit(delegate* unmanaged[Stdcall]<Logger*, nint, void> write, in string message)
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

	internal void Log(in string message) => Emit(LoggerPtr->Log, message);
	internal void Info(in string message) => Emit(LoggerPtr->Info, message);
	internal void Warn(in string message) => Emit(LoggerPtr->Warn, message);
	internal void Error(in string message) => Emit(LoggerPtr->Error, message);
	internal void Verbose(in string message) => Emit(LoggerPtr->Verbose, message);
}
