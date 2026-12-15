using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WinRTOutput;

internal sealed unsafe class StringPointer : SafeHandleZeroOrMinusOneIsInvalid
{
	internal static nint DangerousAllocateStringPointer(in string str)
	{
		var result = (nint)NativeMemory.AlignedAlloc((nuint)(sizeof(char) * (str.Length + 1)), 32);
		fixed (char* source = str)
		{
			NativeMemory.Copy(source, (char*)result, (nuint)str.Length * sizeof(char));
		}

		((char*)result)[str.Length] = '\0';
		return result;
	}
	internal static void DangerousFreeStringPointer(in nint ptr) => NativeMemory.AlignedFree((void*)ptr);
	internal StringPointer(in string str) : base(true) => handle = DangerousAllocateStringPointer(in str);
	protected override bool ReleaseHandle()
	{
		DangerousFreeStringPointer(handle);
		return true;
	}
}

internal sealed unsafe class Logging(in nint ptr)
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	private readonly ref struct Logger
	{
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Log;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> LogInfo;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Warn;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> Err;
		internal readonly delegate* unmanaged[Stdcall]<Logger*, nint, void> VerboseLog;
	}
	private Logger* LoggerPtr { get; } = (Logger*)ptr;

	internal void Log(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Log(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void LogInfo(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->LogInfo(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void Warn(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Warn(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void Err(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->Err(LoggerPtr, messagePtr.DangerousGetHandle());
	}
	internal void VerboseLog(in string message)
	{
		using var messagePtr = new StringPointer(message);
		LoggerPtr->VerboseLog(LoggerPtr, messagePtr.DangerousGetHandle());
	}
}

internal sealed class MediaStreamSourceCallbacks(Output.OutputInfo outputInfo, Logging? logger)
{
	private int CurrentVideoFrameIndex { get; set; }
	private int CurrentAudioSampleIndex { get; set; }
	internal bool Aborted { get; private set; }
	internal void Starting(MediaStreamSource _, MediaStreamSourceStartingEventArgs args)
	{
		logger?.LogInfo("MSS starting...");
		args.Request.SetActualStartPosition(TimeSpan.Zero);
	}
	internal unsafe void SampleRequested(MediaStreamSource _, MediaStreamSourceSampleRequestedEventArgs args)
	{
		var request = args.Request;

		// Returning null for both streams ends the transcode. The
		// Aborted flag is what keeps that from being reported as a
		// successful, merely shorter, output.
		if (outputInfo.IsAborted())
		{
			Aborted = true;
			request.Sample = null;
			return;
		}

		switch (request.StreamDescriptor)
		{
			case VideoStreamDescriptor:
				if (CurrentVideoFrameIndex >= outputInfo.frameCount)
				{
					request.Sample = null;
					return;
				}

				outputInfo.SetEstimatedTimeOfCompletion(CurrentVideoFrameIndex, outputInfo.frameCount);
				// func_get_video(frame, format). format 'YUY2' = 0x32595559.
				var videoFramePixels = (byte*)outputInfo.GetVideoFramePixels(CurrentVideoFrameIndex, 0x32595559u);
				if (videoFramePixels is null)
				{
					request.Sample = null;
					return;
				}

				var videoFrameBuffer = new Windows.Storage.Streams.Buffer((uint)(outputInfo.width * outputInfo.height * 2));
				// Buffer.Length starts at 0, not Capacity. Without this the
				// copy below copies nothing and every sample is empty.
				videoFrameBuffer.Length = videoFrameBuffer.Capacity;
				new ReadOnlySpan<byte>(videoFramePixels, (int)videoFrameBuffer.Length)
				.ToArray()
				.AsSpan()
				.CopyTo(videoFrameBuffer);
				var videoSample = MediaStreamSample.CreateFromBuffer
				(
					videoFrameBuffer,
					TimeSpan.FromSeconds((double)outputInfo.scale / outputInfo.rate * CurrentVideoFrameIndex)
				);
				videoSample.Duration = TimeSpan.FromSeconds((double)outputInfo.scale / outputInfo.rate);
				request.Sample = videoSample;
				++CurrentVideoFrameIndex;
				return;

			case AudioStreamDescriptor:
				// func_get_audio(start, length, readed, format).
				// format 1 = WAVE_FORMAT_PCM (PCM 16bit). Ask for at most one second.
				var requestedSampleCount = Math.Min
				(
					outputInfo.audioRate,
					outputInfo.audioSamplingCount - CurrentAudioSampleIndex
				);
				if (requestedSampleCount <= 0)
				{
					request.Sample = null;
					return;
				}

				var audioSampleData = (byte*)outputInfo.GetAudioSample
				(
					CurrentAudioSampleIndex,
					requestedSampleCount,
					out var actualSampleCount,
					1u
				);
				if (actualSampleCount == 0 || audioSampleData is null)
				{
					request.Sample = null;
					return;
				}

				var audioSampleBuffer = new Windows.Storage.Streams.Buffer((uint)(actualSampleCount * outputInfo.audioChannelCount * 2));
				audioSampleBuffer.Length = audioSampleBuffer.Capacity;

				new ReadOnlySpan<byte>(audioSampleData, (int)audioSampleBuffer.Length)
				.ToArray()
				.AsSpan()
				.CopyTo(audioSampleBuffer);
				var audioSample = MediaStreamSample.CreateFromBuffer
				(
					audioSampleBuffer,
					TimeSpan.FromSeconds((double)CurrentAudioSampleIndex / outputInfo.audioRate)
				);
				audioSample.Duration = TimeSpan.FromSeconds((double)actualSampleCount / outputInfo.audioRate);
				request.Sample = audioSample;
				CurrentAudioSampleIndex += actualSampleCount;
				return;

			default:
				return;
		}
	}
}

// WinRT apartment initialization for the dedicated worker thread.
// RO_INIT_MULTITHREADED = 1. S_OK (0) and S_FALSE (1, already initialized
// for MTA) are both success; only pair RoUninitialize with a success.
internal static partial class UnsafeNativeMethods
{
	[LibraryImport("combase.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	internal static partial int RoInitialize(int initType);
	[LibraryImport("combase.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	internal static partial void RoUninitialize();
}

static partial class Output
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	internal readonly unsafe struct OutputInfo
	{
		internal readonly int flags;
		internal readonly int width, height;
		internal readonly int rate, scale;
		internal readonly int frameCount;
		internal readonly int audioRate;
		internal readonly int audioChannelCount;
		internal readonly int audioSamplingCount;
		internal readonly nint destination;
		internal readonly delegate* unmanaged[Stdcall]<int, uint, void*> GetVideoFramePixels;
		internal readonly delegate* unmanaged[Stdcall]<int, int, out int, uint, void*> GetAudioSample;
		internal readonly delegate* unmanaged[Stdcall]<bool> IsAborted;
		internal readonly delegate* unmanaged[Stdcall]<int, int, void> SetEstimatedTimeOfCompletion;
		internal readonly delegate* unmanaged[Stdcall]<int, int, void> SetBufferCacheSize;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	private unsafe struct OutputPluginTable
	{
		internal int flags;
		internal nint pluginName;
		internal nint fileFilters;
		internal nint pluginDescription;
		internal delegate* unmanaged[Stdcall]<nint, bool> Output;
		internal delegate* unmanaged[Stdcall]<nint, nint, bool> OpenOutputConfiguration;
		// func_get_config_text in the SDK table. This was missing, which
		// shifted the two project-config pointers and made the struct
		// smaller than OUTPUT_PLUGIN_TABLE.
		internal delegate* unmanaged[Stdcall]<nint> GetConfigurationText;
		internal delegate* unmanaged[Stdcall]<nint, bool> LoadProjectConfiguration;
		internal delegate* unmanaged[Stdcall]<nint, bool> SaveProjectConfiguration;
	}

	private static Logging? Logger { get; set; }
	private static unsafe OutputPluginTable* PluginTable { get; set; }

	// The plugin entry point is synchronous and cannot be async. Blocking this
	// thread is expected; what must not be blocked is the thread that owns the
	// WinRT objects and receives MediaStreamSource events. So the whole WinRT
	// pipeline (object creation included) runs on one dedicated MTA thread
	// with no SynchronizationContext, and this thread only joins it.
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool OutputFile(nint ptr) => OutputFileCore(ptr);

	private static bool OutputFileCore(in nint ptr)
	{
		try
		{
			Logger?.LogInfo("Beginning...");
			var outputInfo = Marshal.PtrToStructure<OutputInfo>(ptr);
			// Copy the destination out while the pointer is known to be valid.
			var destination = Marshal.PtrToStringUni(outputInfo.destination)
				?? throw new InvalidOperationException("destination is null");

			var result = false;
			Exception? failure = null;
			var thread = new Thread(() =>
			{
				var hr = UnsafeNativeMethods.RoInitialize(1);
				try
				{
					if (hr < 0)
					{
						throw new InvalidOperationException($"RoInitialize failed: 0x{hr:X8}");
					}

					result = OutputFileAsync(outputInfo, destination).GetAwaiter().GetResult();
				}
#pragma warning disable CA1031 // Do not catch general exception types
				catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
				{
					failure = ex;
				}
				finally
				{
					if (hr >= 0)
					{
						UnsafeNativeMethods.RoUninitialize();
					}
				}
			});
			thread.SetApartmentState(ApartmentState.MTA);
			thread.Name = "WinRTOutput";
			thread.Start();
			thread.Join();

			if (failure is not null)
			{
				Logger?.Err(failure.ToString());
				return false;
			}

			return result;
		}
#pragma warning disable CA1031 // Do not catch general exception types
		catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
		{
			// Never let an exception cross into AviUtl2.
			Logger?.Err(ex.ToString());
			return false;
		}
	}

	private static async Task<bool> OutputFileAsync(OutputInfo outputInfo, string destination)
	{
		Logger?.LogInfo($"Input: {outputInfo.width}x{outputInfo.height} {outputInfo.rate}/{outputInfo.scale}fps {outputInfo.frameCount} frames, audio {outputInfo.audioRate}Hz {outputInfo.audioChannelCount}ch {outputInfo.audioSamplingCount} samples.");
		Logger?.LogInfo("Configuring video input...");
		var inputVideoEncodingProperties = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Yuy2, (uint)outputInfo.width, (uint)outputInfo.height);
		var inputVideoStreamDescriptor = new VideoStreamDescriptor(inputVideoEncodingProperties);
		inputVideoStreamDescriptor.EncodingProperties.FrameRate.Numerator = (uint)outputInfo.rate;
		inputVideoStreamDescriptor.EncodingProperties.FrameRate.Denominator = (uint)outputInfo.scale;

		Logger?.LogInfo("Configuring audio input...");
		var inputAudioEncodingProperties = AudioEncodingProperties.CreatePcm((uint)outputInfo.audioRate, (uint)outputInfo.audioChannelCount, 16);
		var inputAudioStreamDescriptor = new AudioStreamDescriptor(inputAudioEncodingProperties);

		var (mediaEncodingProfile, formatName) = CreateProfile(destination);
		Logger?.LogInfo($"Output format is {formatName}.");

		Logger?.LogInfo("Preparing media stream...");
		// Audio-only profiles (M4A, MP3, ...) must not be given a video
		// stream: the transcoder rejects the combination instead of
		// dropping the video. Their Video property is null.
		var mediaStreamSource = mediaEncodingProfile.Video is null
			? new MediaStreamSource(inputAudioStreamDescriptor)
			: new MediaStreamSource(inputVideoStreamDescriptor, inputAudioStreamDescriptor);

		var callbacks = new MediaStreamSourceCallbacks(outputInfo, Logger);
		mediaStreamSource.Starting += callbacks.Starting;
		mediaStreamSource.SampleRequested += callbacks.SampleRequested;

		Logger?.LogInfo("Preparing media transcoder...");
		var mediaTranscoder = new MediaTranscoder
		{
			HardwareAccelerationEnabled = HardwareAcceleration
		};

		Logger?.LogInfo("Preparing destination file...");
		using var outputDestination = await FileRandomAccessStream.OpenAsync
			(
			destination,
			FileAccessMode.ReadWrite,
			StorageOpenOptions.AllowReadersAndWriters,
			FileOpenDisposition.CreateAlways
			).AsTask().ConfigureAwait(false);

		Logger?.LogInfo("Preparing transcoder...");
		var result = await mediaTranscoder.PrepareMediaStreamSourceTranscodeAsync
			(
			mediaStreamSource,
			outputDestination,
			mediaEncodingProfile
			).AsTask().ConfigureAwait(false);
		if (!result.CanTranscode)
		{
			switch (result.FailureReason)
			{
				case TranscodeFailureReason.CodecNotFound:
					Logger?.Err("Codec not found");
					break;
				case TranscodeFailureReason.InvalidProfile:
					Logger?.Err("Invalid profile");
					break;
				case TranscodeFailureReason.Unknown:
					Logger?.Err("Unknown error");
					break;
				case TranscodeFailureReason.None:
				default:
					break;
			}

			return false;
		}

		Logger?.LogInfo("Working...");
		await result.TranscodeAsync().AsTask().ConfigureAwait(false);
		if (callbacks.Aborted)
		{
			Logger?.LogInfo("Aborted.");
			return false;
		}

		Logger?.LogInfo("Done.");
		return true;
	}

	// One profile per extension. CreateHevc, CreateAv1, and CreateVp9
	// are codec profiles in an MP4 container, so no extension selects
	// them unambiguously; CreateAlac shares .m4a with CreateM4a. Those
	// four are left out rather than guessed from the file name.
	private static (MediaEncodingProfile Profile, string Name) CreateProfile(string destination) =>
		Path.GetExtension(destination).ToUpperInvariant() switch
		{
			".MP4" => (MediaEncodingProfile.CreateMp4(VideoQuality), "MP4"),
			".WMV" => (MediaEncodingProfile.CreateWmv(VideoQuality), "WMV"),
			".AVI" => (MediaEncodingProfile.CreateAvi(VideoQuality), "AVI"),
			".M4A" => (MediaEncodingProfile.CreateM4a(AudioQuality), "M4A"),
			".MP3" => (MediaEncodingProfile.CreateMp3(AudioQuality), "MP3"),
			".WMA" => (MediaEncodingProfile.CreateWma(AudioQuality), "WMA"),
			".WAV" => (MediaEncodingProfile.CreateWav(AudioQuality), "WAV"),
			".FLAC" => (MediaEncodingProfile.CreateFlac(AudioQuality), "FLAC"),
			var extension => throw new InvalidOperationException($"Unsupported output extension: {extension}"),
		};

	private static nint ConfigurationText { get; set; }

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static nint GetConfigurationText()
	{
		if (ConfigurationText != 0)
		{
			StringPointer.DangerousFreeStringPointer(ConfigurationText);
		}

		ConfigurationText = StringPointer.DangerousAllocateStringPointer(
			$"Video {VideoQuality}, Audio {AudioQuality}, Hardware acceleration {(HardwareAcceleration ? "on" : "off")}");
		return ConfigurationText;
	}

	// Settings, persisted in the project file. The defaults match the
	// values that were hard-coded before the dialog existed.
	private static VideoEncodingQuality VideoQuality { get; set; } = VideoEncodingQuality.HD1080p;
	private static AudioEncodingQuality AudioQuality { get; set; } = AudioEncodingQuality.High;
	private static bool HardwareAcceleration { get; set; } = true;

	private static readonly VideoEncodingQuality[] VideoQualities =
	[
		VideoEncodingQuality.Uhd4320p,
		VideoEncodingQuality.Uhd2160p,
		VideoEncodingQuality.HD1080p,
		VideoEncodingQuality.HD720p,
		VideoEncodingQuality.Wvga,
		VideoEncodingQuality.Ntsc,
		VideoEncodingQuality.Pal,
		VideoEncodingQuality.Vga,
		VideoEncodingQuality.Qvga,
	];
	private static readonly string[] VideoQualityNames =
	[
		"Uhd4320p", "Uhd2160p", "HD1080p", "HD720p",
		"Wvga", "Ntsc", "Pal", "Vga", "Qvga",
	];
	private static readonly string[] AudioQualityNames = ["High", "Medium", "Low"];
	private static readonly AudioEncodingQuality[] AudioQualities =
	[
		AudioEncodingQuality.High,
		AudioEncodingQuality.Medium,
		AudioEncodingQuality.Low,
	];

	[StructLayout(LayoutKind.Sequential)]
	private readonly unsafe struct ProjectFile
	{
		internal readonly delegate* unmanaged[Stdcall]<nint, nint> GetParamString;
		internal readonly delegate* unmanaged[Stdcall]<nint, nint, void> SetParamString;
	}

	private static unsafe string? GetProjectParam(ProjectFile project, string key)
	{
		var keyBytes = System.Text.Encoding.UTF8.GetBytes(key + '\0');
		fixed (byte* keyPtr = keyBytes)
		{
			var value = project.GetParamString((nint)keyPtr);
			return value == 0 ? null : Marshal.PtrToStringUTF8(value);
		}
	}

	private static unsafe void SetProjectParam(ProjectFile project, string key, string value)
	{
		var keyBytes = System.Text.Encoding.UTF8.GetBytes(key + '\0');
		var valueBytes = System.Text.Encoding.UTF8.GetBytes(value + '\0');
		fixed (byte* keyPtr = keyBytes)
		fixed (byte* valuePtr = valueBytes)
		{
			project.SetParamString((nint)keyPtr, (nint)valuePtr);
		}
	}

	private static T ParseQuality<T>(string? value, T[] values, T fallback) where T : struct, Enum
	{
		if (int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
		{
			foreach (var candidate in values)
			{
				if (Convert.ToInt32(candidate, System.Globalization.CultureInfo.InvariantCulture) == parsed)
				{
					return candidate;
				}
			}
		}

		return fallback;
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool LoadProjectConfiguration(nint project)
	{
		var projectFile = Marshal.PtrToStructure<ProjectFile>(project);
		VideoQuality = ParseQuality(GetProjectParam(projectFile, "WinRTOutput: Video quality"), VideoQualities, VideoQuality);
		AudioQuality = ParseQuality(GetProjectParam(projectFile, "WinRTOutput: Audio quality"), AudioQualities, AudioQuality);
		HardwareAcceleration = GetProjectParam(projectFile, "WinRTOutput: Hardware acceleration") != "0";
		return true;
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool SaveProjectConfiguration(nint project)
	{
		var projectFile = Marshal.PtrToStructure<ProjectFile>(project);
		SetProjectParam(projectFile, "WinRTOutput: Video quality", ((int)VideoQuality).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: Audio quality", ((int)AudioQuality).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: Hardware acceleration", HardwareAcceleration ? "1" : "0");
		return true;
	}

	private const int VideoQualityComboId = 1001;
	private const int AudioQualityComboId = 1002;
	private const int HardwareAccelerationCheckId = 1003;

	[LibraryImport("user32.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint GetDlgItem(nint dialog, int id);

	[LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);

	[StructLayout(LayoutKind.Sequential)]
	private struct WindowClassEx
	{
		internal uint Size;
		internal uint Style;
		internal nint WindowProc;
		internal int ClassExtra;
		internal int WindowExtra;
		internal nint Instance;
		internal nint Icon;
		internal nint Cursor;
		internal nint Background;
		internal nint MenuName;
		internal nint ClassName;
		internal nint IconSmall;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Message
	{
		internal nint Window;
		internal uint Id;
		internal nint WParam;
		internal nint LParam;
		internal uint Time;
		internal int PointX;
		internal int PointY;
		internal uint Private;
	}

	[LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial ushort RegisterClassEx(in WindowClassEx windowClass);

	[LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint CreateWindowEx(uint exStyle, string className, string? windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

	[LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);

	[LibraryImport("user32.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial int DestroyWindow(nint window);

	[LibraryImport("user32.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial int EnableWindow(nint window, int enable);

	[LibraryImport("user32.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial int IsWindow(nint window);

	[LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial int GetMessage(out Message message, nint window, uint min, uint max);

	[LibraryImport("user32.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial int TranslateMessage(in Message message);

	[LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint DispatchMessage(in Message message);

	[LibraryImport("user32.dll", EntryPoint = "IsDialogMessageW")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial int IsDialogMessage(nint dialog, in Message message);

	[LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint LoadCursor(nint instance, nint cursorName);

	[LibraryImport("gdi32.dll")]
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static partial nint GetStockObject(int objectId);

	private static unsafe void AddComboItems<T>(nint dialog, int id, string[] names, T[] values, T selected) where T : struct, Enum
	{
		const uint CB_ADDSTRING = 0x0143;
		const uint CB_SETCURSEL = 0x014E;
		var combo = GetDlgItem(dialog, id);
		for (var i = 0; i < values.Length; ++i)
		{
			fixed (char* name = names[i])
			{
				_ = SendMessage(combo, CB_ADDSTRING, 0, (nint)name);
			}

			if (values[i].Equals(selected))
			{
				_ = SendMessage(combo, CB_SETCURSEL, i, 0);
			}
		}
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static nint ConfigurationWindowProc(nint window, uint message, nint wParam, nint lParam)
	{
		try
		{
			return ConfigurationWindowProcCore(window, message, wParam, lParam);
		}
#pragma warning disable CA1031 // Do not catch general exception types
		catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
		{
			// Never let an exception cross into user32.
			Logger?.Err(ex.ToString());
			_ = DestroyWindow(window);
			return 0;
		}
	}

	private static nint ConfigurationWindowProcCore(nint window, uint message, nint wParam, nint lParam)
	{
		const uint WM_COMMAND = 0x0111;
		const uint WM_CLOSE = 0x0010;
		const uint CB_GETCURSEL = 0x0147;
		const uint BM_GETCHECK = 0x00F0;
		const int IDOK = 1;
		const int IDCANCEL = 2;

		switch (message)
		{
			case WM_COMMAND:
				switch ((int)(wParam & 0xFFFF))
				{
					case IDOK:
						var videoIndex = (int)SendMessage(GetDlgItem(window, VideoQualityComboId), CB_GETCURSEL, 0, 0);
						if (videoIndex >= 0 && videoIndex < VideoQualities.Length)
						{
							VideoQuality = VideoQualities[videoIndex];
						}

						var audioIndex = (int)SendMessage(GetDlgItem(window, AudioQualityComboId), CB_GETCURSEL, 0, 0);
						if (audioIndex >= 0 && audioIndex < AudioQualities.Length)
						{
							AudioQuality = AudioQualities[audioIndex];
						}

						HardwareAcceleration = SendMessage(GetDlgItem(window, HardwareAccelerationCheckId), BM_GETCHECK, 0, 0) != 0;
						_ = DestroyWindow(window);
						return 0;
					case IDCANCEL:
						_ = DestroyWindow(window);
						return 0;
					default:
						return DefWindowProc(window, message, wParam, lParam);
				}
			case WM_CLOSE:
				_ = DestroyWindow(window);
				return 0;
			default:
				return DefWindowProc(window, message, wParam, lParam);
		}
	}

	private static bool ConfigurationClassRegistered { get; set; }

	// A plain window with child controls and its own modal loop.
	// DialogBoxIndirectParam with an in-memory template returned -1
	// and then faulted inside user32, so the template path is avoided.
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe bool OpenOutputConfiguration(nint hwnd, nint dllHinst)
	{
		const uint WS_POPUP = 0x80000000;
		const uint WS_VISIBLE = 0x10000000;
		const uint WS_CAPTION = 0x00C00000;
		const uint WS_SYSMENU = 0x00080000;
		const uint WS_CHILD = 0x40000000;
		const uint WS_TABSTOP = 0x00010000;
		const uint WS_VSCROLL = 0x00200000;
		const uint WS_EX_DLGMODALFRAME = 0x00000001;
		const uint CBS_DROPDOWNLIST = 0x00000003;
		const uint BS_AUTOCHECKBOX = 0x00000003;
		const uint BS_DEFPUSHBUTTON = 0x00000001;
		const uint WM_SETFONT = 0x0030;
		const uint BM_SETCHECK = 0x00F1;
		const int CW_USEDEFAULT = unchecked((int)0x80000000);
		const int DEFAULT_GUI_FONT = 17;
		const int COLOR_WINDOW = 5;

		try
		{
			if (!ConfigurationClassRegistered)
			{
				fixed (char* className = "WinRTOutputConfiguration")
				{
					var windowClass = new WindowClassEx
					{
						Size = (uint)sizeof(WindowClassEx),
						WindowProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&ConfigurationWindowProc,
						Instance = dllHinst,
						Cursor = LoadCursor(0, 32512), // IDC_ARROW
						Background = COLOR_WINDOW + 1,
						ClassName = (nint)className,
					};
					if (RegisterClassEx(in windowClass) == 0)
					{
						Logger?.Err($"RegisterClassEx failed: {Marshal.GetLastPInvokeError()}");
						return false;
					}
				}

				ConfigurationClassRegistered = true;
			}

			var dialog = CreateWindowEx(
				WS_EX_DLGMODALFRAME, "WinRTOutputConfiguration", "WinRTOutput 設定",
				WS_POPUP | WS_CAPTION | WS_SYSMENU | WS_VISIBLE,
				CW_USEDEFAULT, CW_USEDEFAULT, 460, 240, hwnd, 0, dllHinst, 0);
			if (dialog == 0)
			{
				Logger?.Err($"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
				return false;
			}

			var font = GetStockObject(DEFAULT_GUI_FONT);

			void Control(string className, string text, uint style, int x, int y, int width, int height, int id)
			{
				var control = CreateWindowEx(
					0, className, text, style | WS_CHILD | WS_VISIBLE,
					x, y, width, height, dialog, id, dllHinst, 0);
				_ = SendMessage(control, WM_SETFONT, font, 1);
			}

			Control("STATIC", "映像品質", 0, 20, 20, 120, 24, -1);
			Control("COMBOBOX", "", CBS_DROPDOWNLIST | WS_VSCROLL | WS_TABSTOP, 160, 16, 240, 200, VideoQualityComboId);
			Control("STATIC", "音声品質", 0, 20, 64, 120, 24, -1);
			Control("COMBOBOX", "", CBS_DROPDOWNLIST | WS_VSCROLL | WS_TABSTOP, 160, 60, 240, 200, AudioQualityComboId);
			Control("BUTTON", "ハードウェアアクセラレーション", BS_AUTOCHECKBOX | WS_TABSTOP, 20, 108, 360, 24, HardwareAccelerationCheckId);
			Control("BUTTON", "OK", BS_DEFPUSHBUTTON | WS_TABSTOP, 180, 168, 100, 28, 1);
			Control("BUTTON", "キャンセル", WS_TABSTOP, 300, 168, 100, 28, 2);

			AddComboItems(dialog, VideoQualityComboId, VideoQualityNames, VideoQualities, VideoQuality);
			AddComboItems(dialog, AudioQualityComboId, AudioQualityNames, AudioQualities, AudioQuality);
			_ = SendMessage(GetDlgItem(dialog, HardwareAccelerationCheckId), BM_SETCHECK, HardwareAcceleration ? 1 : 0, 0);

			_ = EnableWindow(hwnd, 0);
			try
			{
				while (IsWindow(dialog) != 0 && GetMessage(out var message, 0, 0, 0) > 0)
				{
					if (IsDialogMessage(dialog, in message) == 0)
					{
						_ = TranslateMessage(in message);
						_ = DispatchMessage(in message);
					}
				}
			}
			finally
			{
				_ = EnableWindow(hwnd, 1);
			}

			return true;
		}
#pragma warning disable CA1031 // Do not catch general exception types
		catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
		{
			Logger?.Err(ex.ToString());
			return false;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "UninitializePlugin", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void UninitializePlugin()
	{
		StringPointer.DangerousFreeStringPointer(PluginTable->pluginName);
		StringPointer.DangerousFreeStringPointer(PluginTable->fileFilters);
		StringPointer.DangerousFreeStringPointer(PluginTable->pluginDescription);
		NativeMemory.Free(PluginTable);
	}
	[UnmanagedCallersOnly(EntryPoint = "InitializeLogger", CallConvs = [typeof(CallConvStdcall)])]
	private static void InitializeLogger(nint ptr) => Logger = new Logging(ptr);

	[UnmanagedCallersOnly(EntryPoint = "GetOutputPluginTable", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe nint GetOutputPluginTable()
	{
		if (PluginTable is null)
		{
			// AllocZeroed, not Alloc: the config function pointers are left
			// null on purpose, and uninitialized memory would hand AviUtl2
			// garbage pointers to call.
			PluginTable = (OutputPluginTable*)NativeMemory.AllocZeroed(1, (nuint)sizeof(OutputPluginTable));
			PluginTable->flags = (1 << 0) | (1 << 1) | (1 << 3); // video, audio, project config
			PluginTable->pluginName = StringPointer.DangerousAllocateStringPointer("WinRTOutput");
			PluginTable->fileFilters = StringPointer.DangerousAllocateStringPointer("MP4 (*.mp4)\0*.mp4\0WMV (*.wmv)\0*.wmv\0AVI (*.avi)\0*.avi\0M4A (*.m4a)\0*.m4a\0MP3 (*.mp3)\0*.mp3\0WMA (*.wma)\0*.wma\0WAV (*.wav)\0*.wav\0FLAC (*.flac)\0*.flac\0");
			PluginTable->pluginDescription = StringPointer.DangerousAllocateStringPointer("WinRTOutput");
			PluginTable->Output = &OutputFile;
			PluginTable->OpenOutputConfiguration = &OpenOutputConfiguration;
			PluginTable->GetConfigurationText = &GetConfigurationText;
			PluginTable->LoadProjectConfiguration = &LoadProjectConfiguration;
			PluginTable->SaveProjectConfiguration = &SaveProjectConfiguration;
		}

		return (nint)PluginTable;
	}
}