using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.WinRT;
using Windows.Win32.UI.WindowsAndMessaging;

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

internal sealed class MediaStreamSourceCallbacks(Output.OutputInfo outputInfo, Logging? logger)
{
	private int CurrentVideoFrameIndex { get; set; }
	private int CurrentAudioSampleIndex { get; set; }
	internal bool IsAborted { get; private set; }
	internal void Starting(MediaStreamSource _, MediaStreamSourceStartingEventArgs args)
	{
		logger?.Info("MSS starting...");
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
			IsAborted = true;
			request.Sample = null;
			return;
		}

		switch (request.StreamDescriptor)
		{
			case VideoStreamDescriptor:
				if (CurrentVideoFrameIndex >= outputInfo.FrameCount)
				{
					request.Sample = null;
					return;
				}

				outputInfo.SetEstimatedTimeOfCompletion(CurrentVideoFrameIndex, outputInfo.FrameCount);
				// func_get_video(frame, format). format 'YUY2' = 0x32595559.
				var videoFramePixels = (byte*)outputInfo.GetVideoFramePixels(CurrentVideoFrameIndex, 0x32595559u);
				if (videoFramePixels is null)
				{
					request.Sample = null;
					return;
				}

				var videoFrameBuffer = new Windows.Storage.Streams.Buffer((uint)(outputInfo.Width * outputInfo.Height * 2));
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
					TimeSpan.FromSeconds((double)outputInfo.Scale / outputInfo.Rate * CurrentVideoFrameIndex)
				);
				videoSample.Duration = TimeSpan.FromSeconds((double)outputInfo.Scale / outputInfo.Rate);
				request.Sample = videoSample;
				++CurrentVideoFrameIndex;
				return;

			case AudioStreamDescriptor:
				// func_get_audio(start, length, readed, format).
				// format 1 = WAVE_FORMAT_PCM (PCM 16bit). Ask for at most one second.
				var requestedSampleCount = Math.Min
				(
					outputInfo.AudioRate,
					outputInfo.AudioSamplingCount - CurrentAudioSampleIndex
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

				var audioSampleBuffer = new Windows.Storage.Streams.Buffer((uint)(actualSampleCount * outputInfo.AudioChannelCount * 2));
				audioSampleBuffer.Length = audioSampleBuffer.Capacity;

				new ReadOnlySpan<byte>(audioSampleData, (int)audioSampleBuffer.Length)
				.ToArray()
				.AsSpan()
				.CopyTo(audioSampleBuffer);
				var audioSample = MediaStreamSample.CreateFromBuffer
				(
					audioSampleBuffer,
					TimeSpan.FromSeconds((double)CurrentAudioSampleIndex / outputInfo.AudioRate)
				);
				audioSample.Duration = TimeSpan.FromSeconds((double)actualSampleCount / outputInfo.AudioRate);
				request.Sample = audioSample;
				CurrentAudioSampleIndex += actualSampleCount;
				return;

			default:
				return;
		}
	}
}

static partial class Output
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	internal readonly unsafe struct OutputInfo
	{
		internal readonly int Flags;
		internal readonly int Width, Height;
		internal readonly int Rate, Scale;
		internal readonly int FrameCount;
		internal readonly int AudioRate;
		internal readonly int AudioChannelCount;
		internal readonly int AudioSamplingCount;
		internal readonly nint Destination;
		internal readonly delegate* unmanaged[Stdcall]<int, uint, void*> GetVideoFramePixels;
		internal readonly delegate* unmanaged[Stdcall]<int, int, out int, uint, void*> GetAudioSample;
		internal readonly delegate* unmanaged[Stdcall]<bool> IsAborted;
		internal readonly delegate* unmanaged[Stdcall]<int, int, void> SetEstimatedTimeOfCompletion;
		internal readonly delegate* unmanaged[Stdcall]<int, int, void> SetBufferCacheSize;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	private unsafe struct OutputPluginTable
	{
		internal int Flags;
		internal nint PluginName;
		internal nint FileFilters;
		internal nint PluginDescription;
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
			Logger?.Info("Beginning...");
			var outputInfo = Marshal.PtrToStructure<OutputInfo>(ptr);
			// Copy the destination out while the pointer is known to be valid.
			var destination = Marshal.PtrToStringUni(outputInfo.Destination)
				?? throw new InvalidOperationException("destination is null");

			var result = false;
			Exception? failure = null;
			var thread = new Thread(() =>
			{
				var hr = PInvoke.RoInitialize(RO_INIT_TYPE.RO_INIT_MULTITHREADED);
				try
				{
					if (hr.Value < 0)
					{
						throw new InvalidOperationException($"RoInitialize failed: 0x{hr.Value:X8}");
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
					if (hr.Value >= 0)
					{
						PInvoke.RoUninitialize();
					}
				}
			});
			thread.SetApartmentState(ApartmentState.MTA);
			thread.Name = "WinRTOutput";
			thread.Start();
			thread.Join();

			if (failure is not null)
			{
				Logger?.Error(failure.ToString());
				return false;
			}

			return result;
		}
#pragma warning disable CA1031 // Do not catch general exception types
		catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
		{
			// Never let an exception cross into AviUtl2.
			Logger?.Error(ex.ToString());
			return false;
		}
	}

	private static async Task<bool> OutputFileAsync(OutputInfo outputInfo, string destination)
	{
		Logger?.Info($"Input: {outputInfo.Width}x{outputInfo.Height} {outputInfo.Rate}/{outputInfo.Scale}fps {outputInfo.FrameCount} frames, audio {outputInfo.AudioRate}Hz {outputInfo.AudioChannelCount}ch {outputInfo.AudioSamplingCount} samples.");
		Logger?.Info("Configuring video input...");
		var inputVideoEncodingProperties = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Yuy2, (uint)outputInfo.Width, (uint)outputInfo.Height);
		var inputVideoStreamDescriptor = new VideoStreamDescriptor(inputVideoEncodingProperties);
		inputVideoStreamDescriptor.EncodingProperties.FrameRate.Numerator = (uint)outputInfo.Rate;
		inputVideoStreamDescriptor.EncodingProperties.FrameRate.Denominator = (uint)outputInfo.Scale;

		Logger?.Info("Configuring audio input...");
		var inputAudioEncodingProperties = AudioEncodingProperties.CreatePcm((uint)outputInfo.AudioRate, (uint)outputInfo.AudioChannelCount, 16);
		var inputAudioStreamDescriptor = new AudioStreamDescriptor(inputAudioEncodingProperties);

		var (mediaEncodingProfile, formatName) = CreateProfile(destination);
		Logger?.Info($"Output format is {formatName}.");

		Logger?.Info("Preparing media stream...");
		// Audio-only profiles (M4A, MP3, ...) must not be given a video
		// stream: the transcoder rejects the combination instead of
		// dropping the video. Their Video property is null.
		var mediaStreamSource = mediaEncodingProfile.Video is null
			? new MediaStreamSource(inputAudioStreamDescriptor)
			: new MediaStreamSource(inputVideoStreamDescriptor, inputAudioStreamDescriptor);

		var callbacks = new MediaStreamSourceCallbacks(outputInfo, Logger);
		mediaStreamSource.Starting += callbacks.Starting;
		mediaStreamSource.SampleRequested += callbacks.SampleRequested;

		Logger?.Info("Preparing media transcoder...");
		var mediaTranscoder = new MediaTranscoder
		{
			HardwareAccelerationEnabled = IsHardwareAccelerationEnabled
		};

		Logger?.Info("Preparing destination file...");
		using var outputDestination = await FileRandomAccessStream.OpenAsync
			(
			destination,
			FileAccessMode.ReadWrite,
			StorageOpenOptions.AllowReadersAndWriters,
			FileOpenDisposition.CreateAlways
			).AsTask().ConfigureAwait(false);

		Logger?.Info("Preparing transcoder...");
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
					Logger?.Error("Codec not found");
					break;
				case TranscodeFailureReason.InvalidProfile:
					Logger?.Error("Invalid profile");
					break;
				case TranscodeFailureReason.Unknown:
					Logger?.Error("Unknown error");
					break;
				case TranscodeFailureReason.None:
				default:
					break;
			}

			return false;
		}

		Logger?.Info("Working...");
		await result.TranscodeAsync().AsTask().ConfigureAwait(false);
		if (callbacks.IsAborted)
		{
			Logger?.Info("Aborted.");
			return false;
		}

		Logger?.Info("Done.");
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
			$"Video {VideoQuality}, Audio {AudioQuality}, Hardware acceleration {(IsHardwareAccelerationEnabled ? "on" : "off")}");
		return ConfigurationText;
	}

	// Settings, persisted in the project file. The defaults match the
	// values that were hard-coded before the dialog existed.
	private static VideoEncodingQuality VideoQuality { get; set; } = VideoEncodingQuality.HD1080p;
	private static AudioEncodingQuality AudioQuality { get; set; } = AudioEncodingQuality.High;
	private static bool IsHardwareAccelerationEnabled { get; set; } = true;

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
		IsHardwareAccelerationEnabled = GetProjectParam(projectFile, "WinRTOutput: Hardware acceleration") != "0";
		return true;
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool SaveProjectConfiguration(nint project)
	{
		var projectFile = Marshal.PtrToStructure<ProjectFile>(project);
		SetProjectParam(projectFile, "WinRTOutput: Video quality", ((int)VideoQuality).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: Audio quality", ((int)AudioQuality).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: Hardware acceleration", IsHardwareAccelerationEnabled ? "1" : "0");
		return true;
	}

	private const int VideoQualityComboId = 1001;
	private const int AudioQualityComboId = 1002;
	private const int HardwareAccelerationCheckId = 1003;

	private static unsafe void AddComboItems<T>(HWND dialog, int id, string[] names, T[] values, T selected) where T : struct, Enum
	{
		var combo = PInvoke.GetDlgItem(dialog, id);
		for (var i = 0; i < values.Length; ++i)
		{
			fixed (char* name = names[i])
			{
				_ = PInvoke.SendMessage(combo, PInvoke.CB_ADDSTRING, default, new LPARAM((nint)name));
			}

			if (values[i].Equals(selected))
			{
				_ = PInvoke.SendMessage(combo, PInvoke.CB_SETCURSEL, new WPARAM((nuint)i), default);
			}
		}
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static LRESULT ConfigurationWindowProc(HWND window, uint message, WPARAM wParam, LPARAM lParam)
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
			Logger?.Error(ex.ToString());
			_ = PInvoke.DestroyWindow(window);
			return default;
		}
	}

	private static LRESULT ConfigurationWindowProcCore(HWND window, uint message, WPARAM wParam, LPARAM lParam)
	{
		const int IDOK = 1;
		const int IDCANCEL = 2;

		switch (message)
		{
			case PInvoke.WM_COMMAND:
				switch ((int)(wParam.Value & 0xFFFF))
				{
					case IDOK:
						var videoIndex = (int)PInvoke.SendMessage(PInvoke.GetDlgItem(window, VideoQualityComboId), PInvoke.CB_GETCURSEL, default, default).Value;
						if (videoIndex >= 0 && videoIndex < VideoQualities.Length)
						{
							VideoQuality = VideoQualities[videoIndex];
						}

						var audioIndex = (int)PInvoke.SendMessage(PInvoke.GetDlgItem(window, AudioQualityComboId), PInvoke.CB_GETCURSEL, default, default).Value;
						if (audioIndex >= 0 && audioIndex < AudioQualities.Length)
						{
							AudioQuality = AudioQualities[audioIndex];
						}

						IsHardwareAccelerationEnabled = PInvoke.SendMessage(PInvoke.GetDlgItem(window, HardwareAccelerationCheckId), PInvoke.BM_GETCHECK, default, default).Value != 0;
						_ = PInvoke.DestroyWindow(window);
						return default;
					case IDCANCEL:
						_ = PInvoke.DestroyWindow(window);
						return default;
					default:
						return PInvoke.DefWindowProc(window, message, wParam, lParam);
				}
			case PInvoke.WM_CLOSE:
				_ = PInvoke.DestroyWindow(window);
				return default;
			default:
				return PInvoke.DefWindowProc(window, message, wParam, lParam);
		}
	}

	private static bool IsConfigurationClassRegistered { get; set; }

	// A plain window with child controls and its own modal loop.
	// DialogBoxIndirectParam with an in-memory template returned -1
	// and then faulted inside user32, so the template path is avoided.
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe bool OpenOutputConfiguration(nint hwnd, nint dllInstance)
	{
		const uint CBS_DROPDOWNLIST = 0x00000003;
		const uint BS_AUTOCHECKBOX = 0x00000003;
		const uint BS_DEFPUSHBUTTON = 0x00000001;
		const int CW_USEDEFAULT = unchecked((int)0x80000000);

		try
		{
			var parent = new HWND((void*)hwnd);
			var instance = new HINSTANCE((void*)dllInstance);

			if (!IsConfigurationClassRegistered)
			{
				fixed (char* className = "WinRTOutputConfiguration")
				{
					var windowClass = new WNDCLASSEXW
					{
						cbSize = (uint)sizeof(WNDCLASSEXW),
						lpfnWndProc = &ConfigurationWindowProc,
						hInstance = instance,
						hCursor = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW),
						hbrBackground = new HBRUSH((void*)((int)SYS_COLOR_INDEX.COLOR_WINDOW + 1)),
						lpszClassName = className,
					};
					if (PInvoke.RegisterClassEx(in windowClass) == 0)
					{
						Logger?.Error($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
						return false;
					}
				}

				IsConfigurationClassRegistered = true;
			}

			HWND dialog;
			fixed (char* className = "WinRTOutputConfiguration")
			fixed (char* title = "WinRTOutput 設定")
			{
				dialog = PInvoke.CreateWindowEx(
					WINDOW_EX_STYLE.WS_EX_DLGMODALFRAME, className, title,
					WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_CAPTION | WINDOW_STYLE.WS_SYSMENU | WINDOW_STYLE.WS_VISIBLE,
					CW_USEDEFAULT, CW_USEDEFAULT, 460, 240, parent, default, instance, null);
			}

			if (dialog.IsNull)
			{
				Logger?.Error($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
				return false;
			}

			var font = PInvoke.GetStockObject(GET_STOCK_OBJECT_FLAGS.DEFAULT_GUI_FONT);

			void Control(string className, string text, WINDOW_STYLE style, int x, int y, int width, int height, int id)
			{
				HWND control;
				fixed (char* classNamePtr = className)
				fixed (char* textPtr = text)
				{
					control = PInvoke.CreateWindowEx(
						default, classNamePtr, textPtr, style | WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_VISIBLE,
						x, y, width, height, dialog, new HMENU(unchecked((void*)(nint)id)), instance, null);
				}

				_ = PInvoke.SendMessage(control, PInvoke.WM_SETFONT, new WPARAM(unchecked((nuint)font.Value)), new LPARAM(1));
			}

			Control("STATIC", "映像品質", default, 20, 20, 120, 24, -1);
			Control("COMBOBOX", "", (WINDOW_STYLE)CBS_DROPDOWNLIST | WINDOW_STYLE.WS_VSCROLL | WINDOW_STYLE.WS_TABSTOP, 160, 16, 240, 200, VideoQualityComboId);
			Control("STATIC", "音声品質", default, 20, 64, 120, 24, -1);
			Control("COMBOBOX", "", (WINDOW_STYLE)CBS_DROPDOWNLIST | WINDOW_STYLE.WS_VSCROLL | WINDOW_STYLE.WS_TABSTOP, 160, 60, 240, 200, AudioQualityComboId);
			Control("BUTTON", "ハードウェアアクセラレーション", (WINDOW_STYLE)BS_AUTOCHECKBOX | WINDOW_STYLE.WS_TABSTOP, 20, 108, 360, 24, HardwareAccelerationCheckId);
			Control("BUTTON", "OK", (WINDOW_STYLE)BS_DEFPUSHBUTTON | WINDOW_STYLE.WS_TABSTOP, 180, 168, 100, 28, 1);
			Control("BUTTON", "キャンセル", WINDOW_STYLE.WS_TABSTOP, 300, 168, 100, 28, 2);

			AddComboItems(dialog, VideoQualityComboId, VideoQualityNames, VideoQualities, VideoQuality);
			AddComboItems(dialog, AudioQualityComboId, AudioQualityNames, AudioQualities, AudioQuality);
			_ = PInvoke.SendMessage(PInvoke.GetDlgItem(dialog, HardwareAccelerationCheckId), PInvoke.BM_SETCHECK, new WPARAM((nuint)(IsHardwareAccelerationEnabled ? 1 : 0)), default);

			_ = PInvoke.EnableWindow(parent, false);
			try
			{
				while (PInvoke.IsWindow(dialog) && PInvoke.GetMessage(out var message, default, 0, 0))
				{
					if (!PInvoke.IsDialogMessage(dialog, in message))
					{
						_ = PInvoke.TranslateMessage(in message);
						_ = PInvoke.DispatchMessage(in message);
					}
				}
			}
			finally
			{
				_ = PInvoke.EnableWindow(parent, true);
			}

			return true;
		}
#pragma warning disable CA1031 // Do not catch general exception types
		catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
		{
			Logger?.Error(ex.ToString());
			return false;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "UninitializePlugin", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void UninitializePlugin()
	{
		StringPointer.DangerousFreeStringPointer(PluginTable->PluginName);
		StringPointer.DangerousFreeStringPointer(PluginTable->FileFilters);
		StringPointer.DangerousFreeStringPointer(PluginTable->PluginDescription);
		NativeMemory.Free(PluginTable);
	}
	[UnmanagedCallersOnly(EntryPoint = "InitializeLogger", CallConvs = [typeof(CallConvStdcall)])]
	private static void InitializeLogger(nint pointer) => Logger = new Logging(pointer);

	[UnmanagedCallersOnly(EntryPoint = "GetOutputPluginTable", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe nint GetOutputPluginTable()
	{
		if (PluginTable is null)
		{
			// AllocZeroed, not Alloc: the config function pointers are left
			// null on purpose, and uninitialized memory would hand AviUtl2
			// garbage pointers to call.
			PluginTable = (OutputPluginTable*)NativeMemory.AllocZeroed(1, (nuint)sizeof(OutputPluginTable));
			PluginTable->Flags = (1 << 0) | (1 << 1) | (1 << 3); // video, audio, project config
			PluginTable->PluginName = StringPointer.DangerousAllocateStringPointer("WinRTOutput");
			PluginTable->FileFilters = StringPointer.DangerousAllocateStringPointer("MP4 (*.mp4)\0*.mp4\0WMV (*.wmv)\0*.wmv\0AVI (*.avi)\0*.avi\0M4A (*.m4a)\0*.m4a\0MP3 (*.mp3)\0*.mp3\0WMA (*.wma)\0*.wma\0WAV (*.wav)\0*.wav\0FLAC (*.flac)\0*.flac\0");
			PluginTable->PluginDescription = StringPointer.DangerousAllocateStringPointer("WinRTOutput");
			PluginTable->Output = &OutputFile;
			PluginTable->OpenOutputConfiguration = &OpenOutputConfiguration;
			PluginTable->GetConfigurationText = &GetConfigurationText;
			PluginTable->LoadProjectConfiguration = &LoadProjectConfiguration;
			PluginTable->SaveProjectConfiguration = &SaveProjectConfiguration;
		}

		return (nint)PluginTable;
	}
}