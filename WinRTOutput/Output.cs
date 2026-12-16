using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.Win32;
using Windows.Win32.System.WinRT;

namespace WinRTOutput;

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

		// OUTPUT_INFO flags: FLAG_VIDEO = 1, FLAG_AUDIO = 2.
		internal bool HasAudio => (Flags & 2) != 0;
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
		internal delegate* unmanaged[Stdcall]<nint> GetConfigurationText;
		internal delegate* unmanaged[Stdcall]<nint, bool> LoadProjectConfiguration;
		internal delegate* unmanaged[Stdcall]<nint, bool> SaveProjectConfiguration;
	}

	internal static Logging? Logger { get; private set; }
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
				if (CodecSupportHint(destination) is { } hint)
				{
					Logger?.Error(hint);
				}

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

		var (mediaEncodingProfile, formatName) = CreateProfile(destination);
		Logger?.Info($"Output format is {formatName}.");

		if (!outputInfo.HasAudio && mediaEncodingProfile.Video is null)
		{
			Logger?.Error($"{formatName} is an audio-only format, but the input has no audio data.");
			return false;
		}

		Logger?.Info("Preparing media stream...");
		// Audio-only profiles (M4A, MP3, ...) must not be given a video
		// stream: the transcoder rejects the combination instead of
		// dropping the video. Their Video property is null. The mirror
		// case is an input without audio data (FLAG_AUDIO unset): drop
		// the profile's audio side as well, or the transcoder waits for
		// audio samples that never come.
		MediaStreamSource mediaStreamSource;
		if (mediaEncodingProfile.Video is null)
		{
			mediaStreamSource = new MediaStreamSource(CreateAudioStreamDescriptor(outputInfo));
		}
		else if (!outputInfo.HasAudio)
		{
			Logger?.Info("No audio data; writing video only.");
			mediaEncodingProfile.Audio = null;
			mediaStreamSource = new MediaStreamSource(inputVideoStreamDescriptor);
		}
		else
		{
			mediaStreamSource = new MediaStreamSource(inputVideoStreamDescriptor, CreateAudioStreamDescriptor(outputInfo));
		}

		var callbacks = new MediaStreamSourceCallbacks(outputInfo, Logger);
		mediaStreamSource.Starting += callbacks.Starting;
		mediaStreamSource.SampleRequested += callbacks.SampleRequested;

		Logger?.Info("Preparing media transcoder...");
		var mediaTranscoder = new MediaTranscoder
		{
			HardwareAccelerationEnabled = OutputConfiguration.IsHardwareAccelerationEnabled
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

			if (CodecSupportHint(destination) is { } hint)
			{
				Logger?.Error(hint);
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

	private static AudioStreamDescriptor CreateAudioStreamDescriptor(OutputInfo outputInfo)
	{
		Logger?.Info("Configuring audio input...");
		var inputAudioEncodingProperties = AudioEncodingProperties.CreatePcm((uint)outputInfo.AudioRate, (uint)outputInfo.AudioChannelCount, 16);
		return new AudioStreamDescriptor(inputAudioEncodingProperties);
	}

	// VP9 and AV1 have no software encoder in Media Foundation, and
	// the Microsoft Store extensions for them are decode-only, so
	// those profiles only work on hardware that can encode them.
	private static string? CodecSupportHint(string destination)
	{
		if (!Path.GetExtension(destination).Equals(".MP4", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		return OutputConfiguration.Mp4Codec switch
		{
			Mp4VideoCodec.Vp9 => "VP9 encoding requires Intel Quick Sync (Gen11 or later) or Arc hardware; NVIDIA NVENC and AMD VCN do not encode VP9.",
			Mp4VideoCodec.Av1 => "AV1 encoding requires NVIDIA RTX 40 or later, AMD RDNA 3 or later, Intel Arc, or Core Ultra hardware.",
			_ => null,
		};
	}

	// One profile per extension, except MP4 and M4A, whose codec is
	// chosen in the configuration: CreateHevc, CreateVp9, and
	// CreateAv1 are codec profiles in an MP4 container, and
	// CreateAlac shares .m4a with CreateM4a.
	private static (MediaEncodingProfile Profile, string Name) CreateProfile(string destination) =>
		Path.GetExtension(destination).ToUpperInvariant() switch
		{
			".MP4" => OutputConfiguration.Mp4Codec switch
			{
				Mp4VideoCodec.Hevc => (MediaEncodingProfile.CreateHevc(OutputConfiguration.VideoQuality), "MP4 (HEVC)"),
				Mp4VideoCodec.Vp9 => (MediaEncodingProfile.CreateVp9(OutputConfiguration.VideoQuality), "MP4 (VP9)"),
				Mp4VideoCodec.Av1 => (MediaEncodingProfile.CreateAv1(OutputConfiguration.VideoQuality), "MP4 (AV1)"),
				_ => (MediaEncodingProfile.CreateMp4(OutputConfiguration.VideoQuality), "MP4 (H.264)"),
			},
			".WMV" => (MediaEncodingProfile.CreateWmv(OutputConfiguration.VideoQuality), "WMV"),
			".AVI" => (MediaEncodingProfile.CreateAvi(OutputConfiguration.VideoQuality), "AVI"),
			".M4A" => OutputConfiguration.M4aCodec == M4aAudioCodec.Alac
				? (MediaEncodingProfile.CreateAlac(OutputConfiguration.AudioQuality), "M4A (ALAC)")
				: (MediaEncodingProfile.CreateM4a(OutputConfiguration.AudioQuality), "M4A (AAC)"),
			".MP3" => (MediaEncodingProfile.CreateMp3(OutputConfiguration.AudioQuality), "MP3"),
			".WMA" => (MediaEncodingProfile.CreateWma(OutputConfiguration.AudioQuality), "WMA"),
			".WAV" => (MediaEncodingProfile.CreateWav(OutputConfiguration.AudioQuality), "WAV"),
			".FLAC" => (MediaEncodingProfile.CreateFlac(OutputConfiguration.AudioQuality), "FLAC"),
			var extension => throw new InvalidOperationException($"Unsupported output extension: {extension}"),
		};

	[UnmanagedCallersOnly(EntryPoint = "UninitializePlugin", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void UninitializePlugin()
	{
		OutputConfiguration.FreeConfigurationText();
		if (PluginTable is not null)
		{
			StringPointer.DangerousFreeStringPointer(PluginTable->PluginName);
			StringPointer.DangerousFreeStringPointer(PluginTable->FileFilters);
			StringPointer.DangerousFreeStringPointer(PluginTable->PluginDescription);
			NativeMemory.Free(PluginTable);
			PluginTable = null;
		}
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
			PluginTable->PluginName = StringPointer.DangerousAllocateStringPointer("WinRT 出力");
			PluginTable->FileFilters = StringPointer.DangerousAllocateStringPointer("MP4 (*.mp4)\0*.mp4\0WMV (*.wmv)\0*.wmv\0AVI (*.avi)\0*.avi\0M4A (*.m4a)\0*.m4a\0MP3 (*.mp3)\0*.mp3\0WMA (*.wma)\0*.wma\0WAV (*.wav)\0*.wav\0FLAC (*.flac)\0*.flac\0");
			PluginTable->PluginDescription = StringPointer.DangerousAllocateStringPointer("WinRTOutput.auo2 (github.com/MonogoiNoobs)");
			PluginTable->Output = &OutputFile;
			PluginTable->OpenOutputConfiguration = &OutputConfiguration.OpenOutputConfiguration;
			PluginTable->GetConfigurationText = &OutputConfiguration.GetConfigurationText;
			PluginTable->LoadProjectConfiguration = &OutputConfiguration.LoadProjectConfiguration;
			PluginTable->SaveProjectConfiguration = &OutputConfiguration.SaveProjectConfiguration;
		}

		return (nint)PluginTable;
	}
}
