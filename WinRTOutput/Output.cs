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
			HardwareAccelerationEnabled = true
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
			".MP4" => (MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p), "MP4"),
			".WMV" => (MediaEncodingProfile.CreateWmv(VideoEncodingQuality.HD1080p), "WMV"),
			".AVI" => (MediaEncodingProfile.CreateAvi(VideoEncodingQuality.HD1080p), "AVI"),
			".M4A" => (MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High), "M4A"),
			".MP3" => (MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High), "MP3"),
			".WMA" => (MediaEncodingProfile.CreateWma(AudioEncodingQuality.High), "WMA"),
			".WAV" => (MediaEncodingProfile.CreateWav(AudioEncodingQuality.High), "WAV"),
			".FLAC" => (MediaEncodingProfile.CreateFlac(AudioEncodingQuality.High), "FLAC"),
			var extension => throw new InvalidOperationException($"Unsupported output extension: {extension}"),
		};

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool OpenOutputConfiguration(nint hwnd, nint dllHinst) => true;

	private static nint ConfigurationText { get; set; }

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static nint GetConfigurationText()
	{
		if (ConfigurationText == 0)
		{
			ConfigurationText = StringPointer.DangerousAllocateStringPointer("");
		}

		return ConfigurationText;
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool LoadProjectConfiguration(nint project) => true;

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool SaveProjectConfiguration(nint project) => true;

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
			PluginTable->flags = (1 << 0) | (1 << 1);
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