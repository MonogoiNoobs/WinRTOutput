using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace WinRTOutput;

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
