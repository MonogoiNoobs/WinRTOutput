# WinRTOutput

WinRTの[MediaTranscoder](https://learn.microsoft.com/en-us/uwp/api/windows.media.transcoding.mediatranscoder)を利用した出力プラグイン。

映像はH.264、HEVC、AVI（非圧縮）の、音声はAAC、Apple Lossless、MP3、WMA、FLAC、WAV（非圧縮）の書き出しに対応。

「ハードウェア・アクセラレーション」オフでHEVCを書き出す際は「[HEVC ビデオ拡張機能](https://apps.microsoft.com/detail/9NMZLZ57R3T7)」（有料）が必要です。

> [!NOTE]
> 出力ファイルの解像度は、「映像品質」に応じた**固定サイズ**です。適宜、引き伸ばされたりします。

> [!IMPORTANT]
> VP9とAV1の書き出しは表示の通り**非推奨**です。一部のGPU等によるハードウェア・アクセラレーション前提な上、MP4コンテナに詰められ、音声はAACとなります。こちらでは**動作は未確認**。

## ライセンス

MIT License
