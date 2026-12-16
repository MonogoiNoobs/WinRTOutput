// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shion Yorigami

using System.Runtime.InteropServices;

namespace WinRTOutput;

/// <summary>
/// Allocates long-lived LPCWSTR strings for the host (plugin name, file filters, configuration text).
/// </summary>
/// <remarks>
/// Marshal.StringToHGlobalUni would do the same job, but AllocHGlobal is a legacy
/// allocator that Microsoft reserves for Win32 APIs that specifically require it,
/// so this stays on NativeMemory.
/// </remarks>
internal static unsafe class StringPointer
{
	/// <summary>
	/// Copies <paramref name="text"/> into unmanaged memory as a null-terminated UTF-16 string.
	/// </summary>
	/// <param name="text">The string to copy.</param>
	/// <returns>A pointer owned by the caller, to be released with <see cref="Free"/>.</returns>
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
	/// <summary>
	/// Releases a pointer returned by <see cref="Alloc"/>.
	/// </summary>
	/// <param name="pointer">The pointer to release.</param>
	internal static void Free(nint pointer) => NativeMemory.Free((void*)pointer);
}
