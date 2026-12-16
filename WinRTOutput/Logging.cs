// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shion Yorigami

using System.Runtime.InteropServices;

namespace WinRTOutput;

/// <summary>
/// Writes log messages through the host logger (logger2.h).
/// </summary>
/// <param name="pointer">Pointer to the host LOG_HANDLE.</param>
internal sealed unsafe class Logging(nint pointer)
{
	/// <summary>
	/// Mirror of the host LOG_HANDLE function table.
	/// </summary>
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

	private const int MaxMessageLength = 1024;

	/// <summary>
	/// Sends one message through the given host log function.
	/// </summary>
	/// <remarks>
	/// logger2.h limits log output to 1024 characters. The message is truncated here
	/// so a long exception string is cut at a known boundary instead of relying on
	/// the host to clip it. At most 1025 chars, so the buffer lives on the stack and
	/// nothing is allocated per message.
	/// </remarks>
	/// <param name="write">The host log function for the message level.</param>
	/// <param name="message">The message to send.</param>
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

	/// <summary>
	/// Sends a log message to the host log.
	/// </summary>
	/// <param name="message">The message to send.</param>
	internal void Log(string message) => Emit(LoggerPtr->Log, message);
	/// <summary>
	/// Sends a info message to the host log.
	/// </summary>
	/// <param name="message">The message to send.</param>
	internal void Info(string message) => Emit(LoggerPtr->Info, message);
	/// <summary>
	/// Sends a warn message to the host log.
	/// </summary>
	/// <param name="message">The message to send.</param>
	internal void Warn(string message) => Emit(LoggerPtr->Warn, message);
	/// <summary>
	/// Sends a error message to the host log.
	/// </summary>
	/// <param name="message">The message to send.</param>
	internal void Error(string message) => Emit(LoggerPtr->Error, message);
	/// <summary>
	/// Sends a verbose message to the host log.
	/// </summary>
	/// <param name="message">The message to send.</param>
	internal void Verbose(string message) => Emit(LoggerPtr->Verbose, message);
}
