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
		var result = (nint)NativeMemory.AlignedAlloc((nuint)(sizeof(char) * (str.Length + 1)), sizeof(char));
		fixed (char* source = str)
		{
			NativeMemory.Copy(source, (char*)result, (nuint)str.Length * sizeof(char));
		}
		((char*)result)[str.Length] = '\0';
		return result;
	}
	internal static void DangerousFreeStringPointer(ref nint ptr) => NativeMemory.AlignedFree((void*)ptr);
	internal StringPointer(in string str) : base(true) => handle = DangerousAllocateStringPointer(in str);
	protected override bool ReleaseHandle()
	{
		DangerousFreeStringPointer(ref handle);
		return true;
	}
}

internal sealed unsafe class Logging(nint logger)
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
	internal void Log(string message)
	{
		using var messagePtr = new StringPointer(message);
		((Logger*)logger)->Log((Logger*)logger, messagePtr.DangerousGetHandle());
	}
	internal void LogInfo(string message)
	{
		using var messagePtr = new StringPointer(message);
		((Logger*)logger)->LogInfo((Logger*)logger, messagePtr.DangerousGetHandle());
	}
	internal void Warn(string message)
	{
		using var messagePtr = new StringPointer(message);
		((Logger*)logger)->Warn((Logger*)logger, messagePtr.DangerousGetHandle());
	}
	internal void Err(string message)
	{
		using var messagePtr = new StringPointer(message);
		((Logger*)logger)->Err((Logger*)logger, messagePtr.DangerousGetHandle());
	}
	internal void VerboseLog(string message)
	{
		using var messagePtr = new StringPointer(message);
		((Logger*)logger)->VerboseLog((Logger*)logger, messagePtr.DangerousGetHandle());
	}
}

internal sealed class MediaStreamSourceCallbacks(Output.OutputInfo outputInfo, Logging? logger)
{
	private int CurrentVideoFrameIndex { get; set; }
	private int CurrentAudioSampleIndex { get; set; }
	internal void Starting(MediaStreamSource _, MediaStreamSourceStartingEventArgs args)
	{
		logger?.LogInfo("MSS starting...");
		args.Request.SetActualStartPosition(TimeSpan.Zero);
	}
	internal unsafe void SampleRequested(MediaStreamSource _, MediaStreamSourceSampleRequestedEventArgs args)
	{
		var request = args.Request;

		switch (request.StreamDescriptor)
		{
			case VideoStreamDescriptor:
				logger?.LogInfo("Video sample requested.");
				if (CurrentVideoFrameIndex >= outputInfo.frameCount)
				{
					request.Sample = null;
					return;
				}
				outputInfo.SetEstimatedTimeOfCompletion(CurrentVideoFrameIndex, outputInfo.frameCount);
				var videoFramePixels = outputInfo.GetVideoFramePixels(outputInfo.frameCount, (uint)CurrentVideoFrameIndex);
				var videoFrameBuffer = new Windows.Storage.Streams.Buffer((uint)(outputInfo.width * outputInfo.height * 2));
				new ReadOnlySpan<byte>(videoFramePixels, (int)videoFrameBuffer.Length)
				.ToArray()
				.AsSpan()
				.CopyTo(videoFrameBuffer);
				request.Sample = MediaStreamSample.CreateFromBuffer
				(
					videoFrameBuffer,
					TimeSpan.FromSeconds((double)outputInfo.scale / outputInfo.rate * CurrentVideoFrameIndex)
				);
				++CurrentVideoFrameIndex;
				return;


			case AudioStreamDescriptor:
				logger?.LogInfo("Audio sample requested.");
				var audioSampleData = outputInfo.GetAudioSample
				(
					outputInfo.audioSamplingCount,
					outputInfo.audioChannelCount,
					out var actualSampleCount,
					(uint)CurrentAudioSampleIndex
				);
				if (actualSampleCount == 0)
				{
					request.Sample = null;
					return;
				}

				var audioSampleBuffer = new Windows.Storage.Streams.Buffer((uint)(actualSampleCount * outputInfo.audioChannelCount * 2));

				new ReadOnlySpan<byte>(audioSampleData, (int)audioSampleBuffer.Length)
				.ToArray()
				.AsSpan()
				.CopyTo(audioSampleBuffer);
				request.Sample = MediaStreamSample.CreateFromBuffer
				(
					audioSampleBuffer,
					TimeSpan.FromSeconds((double)outputInfo.audioSamplingCount / outputInfo.audioRate)
				);
				CurrentAudioSampleIndex += outputInfo.audioRate;
				return;

			default:
				return;
		}
	}
}

sealed class Output
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	internal readonly struct OutputInfo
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
	private struct OutputPluginTable
	{
		internal int flags;
		internal nint pluginName;
		internal nint fileFilters;
		internal nint pluginDescription;
		internal delegate* unmanaged[Stdcall]<nint, bool> Output;
		internal delegate* unmanaged[Stdcall]<nint, nint, bool> OpenOutputConfiguration;
		internal delegate* unmanaged[Stdcall]<nint, bool> LoadProjectConfiguration;
		internal delegate* unmanaged[Stdcall]<nint, bool> SaveProjectConfiguration;
	}

	private static Logging? Logger { get; set; }
	private static OutputPluginTable pluginTable;

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static bool OutputFile(nint ptr)
	{
		var outputInfo = Unsafe.BitCast<nint, OutputInfo>(ptr);

		Logger?.LogInfo("Configuring video input...");
		var inputVideoEncodingProperties = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Yuy2, (uint)outputInfo.width, (uint)outputInfo.height);
		var inputVideoStreamDescriptor = new VideoStreamDescriptor(inputVideoEncodingProperties);
		inputVideoStreamDescriptor.EncodingProperties.FrameRate.Numerator = (uint)outputInfo.rate;
		inputVideoStreamDescriptor.EncodingProperties.FrameRate.Denominator = (uint)outputInfo.scale;

		Logger?.LogInfo("Configuring audio input...");
		var inputAudioEncodingProperties = AudioEncodingProperties.CreatePcm((uint)outputInfo.audioRate, (uint)outputInfo.audioChannelCount, 16);
		var inputAudioStreamDescriptor = new AudioStreamDescriptor(inputAudioEncodingProperties);

		Logger?.LogInfo("Preparing media stream...");
		var mediaStreamSource = new MediaStreamSource(inputVideoStreamDescriptor, inputAudioStreamDescriptor);

		var callbacks = new MediaStreamSourceCallbacks(outputInfo, Logger);
		mediaStreamSource.Starting += callbacks.Starting;
		mediaStreamSource.SampleRequested += callbacks.SampleRequested;

		Logger?.LogInfo("Output format is MP4.");
		var mediaEncodingProfile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);

		Logger?.LogInfo("Preparing media transcoder...");
		var mediaTranscoder = new MediaTranscoder
		{
			HardwareAccelerationEnabled = true
		};

		Logger?.LogInfo("Preparing destination file...");
		using var outputDestination = Task.Run(async () => await FileRandomAccessStream.OpenAsync
			(
			Marshal.PtrToStringUni(outputInfo.destination),
			FileAccessMode.ReadWrite,
			StorageOpenOptions.AllowReadersAndWriters,
			FileOpenDisposition.CreateAlways
			))
			.GetAwaiter().GetResult();

		Logger?.LogInfo("Preparing transcoder...");
		var result = Task.Run(async () => await mediaTranscoder.PrepareMediaStreamSourceTranscodeAsync
			(
			mediaStreamSource,
			outputDestination,
			mediaEncodingProfile
			))
			.GetAwaiter().GetResult();
		if (result.CanTranscode)
		{
			Logger?.LogInfo("Working...");
			Task.Run(async () => await result.TranscodeAsync()).GetAwaiter().GetResult();
		}
		else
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
			}
			return false;
		}

		return true;
	}
	[UnmanagedCallersOnly(EntryPoint = "InitializePlugin", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe bool InitializePlugin(uint _)
	{
		pluginTable = Unsafe.BitCast<nint, OutputPluginTable>((nint)NativeMemory.Alloc((nuint)sizeof(OutputPluginTable)));
		pluginTable.flags = (1 << 0) | (1 << 1);
		pluginTable.pluginName = StringPointer.DangerousAllocateStringPointer("WinRTOutput");
		pluginTable.fileFilters = StringPointer.DangerousAllocateStringPointer("MP4 (*.mp4)\0*.mp4\0");
		pluginTable.pluginDescription = StringPointer.DangerousAllocateStringPointer("WinRTOutput");
		pluginTable.Output = &OutputFile;
		return true;
	}
	[UnmanagedCallersOnly(EntryPoint = "UninitializePlugin", CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void UninitializePlugin()
	{
		StringPointer.DangerousFreeStringPointer(ref pluginTable.pluginName);
		StringPointer.DangerousFreeStringPointer(ref pluginTable.fileFilters);
		StringPointer.DangerousFreeStringPointer(ref pluginTable.pluginDescription);
		NativeMemory.Free((void*)Unsafe.BitCast<OutputPluginTable, nint>(pluginTable));
	}
	[UnmanagedCallersOnly(EntryPoint = "InitializeLogger", CallConvs = [typeof(CallConvStdcall)])]
	private static void InitializeLogger(nint ptr) => Logger = new Logging(ptr);

	[UnmanagedCallersOnly(EntryPoint = "GetOutputPluginTable", CallConvs = [typeof(CallConvStdcall)])]
	private static nint GetOutputPluginTable() => Unsafe.BitCast<OutputPluginTable, nint>(pluginTable);
}