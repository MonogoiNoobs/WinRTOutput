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

	internal void Log(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Log(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void Info(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Info(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void Warn(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Warn(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void Error(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Error(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void Verbose(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Verbose(LoggerPtr, messagePtr.DangerousGetHandle());
	}
}
