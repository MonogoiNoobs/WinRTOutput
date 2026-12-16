// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shion Yorigami

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Media.MediaProperties;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace WinRTOutput;

/// <summary>
/// Video codec choices for MP4 output.
/// </summary>
internal enum Mp4VideoCodec
{
	H264,
	Hevc,
	Vp9,
	Av1,
}

/// <summary>
/// Audio codec choices for M4A output.
/// </summary>
internal enum M4aAudioCodec
{
	Aac,
	Alac,
}

/// <summary>
/// Output settings, their project-file persistence, and the configuration dialog.
/// </summary>
internal static class OutputConfiguration
{
	private static nint ConfigurationText { get; set; }

	/// <summary>
	/// Plugin entry point (func_get_config_text): returns a one-line summary of the current settings.
	/// </summary>
	/// <remarks>The returned string is owned by this plugin and freed on the next call or at uninitialize.</remarks>
	/// <returns>Pointer to the null-terminated UTF-16 summary.</returns>
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	internal static nint GetConfigurationText()
	{
		if (ConfigurationText != 0)
		{
			StringPointer.Free(ConfigurationText);
		}

		ConfigurationText = StringPointer.Alloc(
			$"{VideoQuality}, audio q={AudioQuality}, MP4={Mp4Codec}, M4A={M4aCodec}, {(IsHardwareAccelerationEnabled ? "hardware" : "software")}");
		return ConfigurationText;
	}

	/// <summary>
	/// Releases the string last returned by <see cref="GetConfigurationText"/>, if any.
	/// </summary>
	internal static void FreeConfigurationText()
	{
		if (ConfigurationText != 0)
		{
			StringPointer.Free(ConfigurationText);
			ConfigurationText = 0;
		}
	}

	/// <summary>
	/// Video quality preset; persisted in the project file. Defaults to the value hard-coded before the dialog existed.
	/// </summary>
	internal static VideoEncodingQuality VideoQuality { get; private set; } = VideoEncodingQuality.HD1080p;
	/// <summary>
	/// Audio quality preset; persisted in the project file.
	/// </summary>
	internal static AudioEncodingQuality AudioQuality { get; private set; } = AudioEncodingQuality.High;
	/// <summary>
	/// Whether the transcoder may use hardware acceleration; persisted in the project file.
	/// </summary>
	internal static bool IsHardwareAccelerationEnabled { get; private set; } = true;
	/// <summary>
	/// Video codec for MP4 output; persisted in the project file.
	/// </summary>
	internal static Mp4VideoCodec Mp4Codec { get; private set; } = Mp4VideoCodec.H264;
	/// <summary>
	/// Audio codec for M4A output; persisted in the project file.
	/// </summary>
	internal static M4aAudioCodec M4aCodec { get; private set; } = M4aAudioCodec.Aac;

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
		"4320p", "2160p", "1080p", "720p",
		"WVGA", "NTSC (アナログ)", "PAL", "VGA", "QVGA",
	];
	private static readonly string[] AudioQualityNames = ["高 (48,000Hz/192kbps)", "中 (44,100Hz/128kbps)", "低 (44,100Hz/96kbps)"];
	private static readonly AudioEncodingQuality[] AudioQualities =
	[
		AudioEncodingQuality.High,
		AudioEncodingQuality.Medium,
		AudioEncodingQuality.Low,
	];
	private static readonly Mp4VideoCodec[] Mp4Codecs = [Mp4VideoCodec.H264, Mp4VideoCodec.Hevc, Mp4VideoCodec.Vp9, Mp4VideoCodec.Av1];
	private static readonly string[] Mp4CodecNames = ["H.264", "HEVC (ハードウェア アクセラレーション推奨)", "VP9 (非推奨)", "AV1 (非推奨)"];
	private static readonly M4aAudioCodec[] M4aCodecs = [M4aAudioCodec.Aac, M4aAudioCodec.Alac];
	private static readonly string[] M4aCodecNames = ["AAC", "Apple® Lossless"];

	/// <summary>
	/// Mirror of the host PROJECT_FILE: the parameter string accessors for project persistence.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	private readonly unsafe struct ProjectFile
	{
		internal readonly delegate* unmanaged[Stdcall]<nint, nint> GetParamString;
		internal readonly delegate* unmanaged[Stdcall]<nint, nint, void> SetParamString;
	}

	/// <summary>
	/// Reads one UTF-8 parameter string from the project file.
	/// </summary>
	/// <param name="project">The host project file accessors.</param>
	/// <param name="key">The parameter key.</param>
	/// <returns>The stored value, or null when the key is absent.</returns>
	private static unsafe string? GetProjectParam(ProjectFile project, string key)
	{
		var keyBytes = System.Text.Encoding.UTF8.GetBytes(key + '\0');
		fixed (byte* keyPtr = keyBytes)
		{
			var value = project.GetParamString((nint)keyPtr);
			return value == 0 ? null : Marshal.PtrToStringUTF8(value);
		}
	}

	/// <summary>
	/// Writes one UTF-8 parameter string to the project file.
	/// </summary>
	/// <param name="project">The host project file accessors.</param>
	/// <param name="key">The parameter key.</param>
	/// <param name="value">The value to store.</param>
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

	/// <summary>
	/// Parses a stored enum value, accepting only values the dialog can produce.
	/// </summary>
	/// <typeparam name="T">The enum type of the setting.</typeparam>
	/// <param name="value">The stored text, or null when absent.</param>
	/// <param name="values">The acceptable values.</param>
	/// <param name="fallback">The value kept when parsing fails or the value is not acceptable.</param>
	/// <returns>The parsed value, or <paramref name="fallback"/>.</returns>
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

	/// <summary>
	/// Plugin entry point: loads the settings from the project file, keeping current values for absent keys.
	/// </summary>
	/// <param name="project">Pointer to the host PROJECT_FILE.</param>
	/// <returns>Always true.</returns>
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	internal static bool LoadProjectConfiguration(nint project)
	{
		var projectFile = Marshal.PtrToStructure<ProjectFile>(project);
		VideoQuality = ParseQuality(GetProjectParam(projectFile, "WinRTOutput: Video quality"), VideoQualities, VideoQuality);
		AudioQuality = ParseQuality(GetProjectParam(projectFile, "WinRTOutput: Audio quality"), AudioQualities, AudioQuality);
		IsHardwareAccelerationEnabled = GetProjectParam(projectFile, "WinRTOutput: Hardware acceleration") != "0";
		Mp4Codec = ParseQuality(GetProjectParam(projectFile, "WinRTOutput: MP4 video codec"), Mp4Codecs, Mp4Codec);
		M4aCodec = ParseQuality(GetProjectParam(projectFile, "WinRTOutput: M4A audio codec"), M4aCodecs, M4aCodec);
		return true;
	}

	/// <summary>
	/// Plugin entry point: saves the settings to the project file.
	/// </summary>
	/// <param name="project">Pointer to the host PROJECT_FILE.</param>
	/// <returns>Always true.</returns>
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	internal static bool SaveProjectConfiguration(nint project)
	{
		var projectFile = Marshal.PtrToStructure<ProjectFile>(project);
		SetProjectParam(projectFile, "WinRTOutput: Video quality", ((int)VideoQuality).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: Audio quality", ((int)AudioQuality).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: Hardware acceleration", IsHardwareAccelerationEnabled ? "1" : "0");
		SetProjectParam(projectFile, "WinRTOutput: MP4 video codec", ((int)Mp4Codec).ToString(System.Globalization.CultureInfo.InvariantCulture));
		SetProjectParam(projectFile, "WinRTOutput: M4A audio codec", ((int)M4aCodec).ToString(System.Globalization.CultureInfo.InvariantCulture));
		return true;
	}

	private const int VideoQualityComboId = 1001;
	private const int AudioQualityComboId = 1002;
	private const int HardwareAccelerationCheckId = 1003;
	private const int Mp4CodecComboId = 1004;
	private const int M4aCodecComboId = 1005;

	/// <summary>
	/// Fills a combo box with the display names and selects the current value.
	/// </summary>
	/// <typeparam name="T">The enum type behind the choices.</typeparam>
	/// <param name="dialog">The dialog window.</param>
	/// <param name="id">Control ID of the combo box.</param>
	/// <param name="names">Display names, parallel to <paramref name="values"/>.</param>
	/// <param name="values">The choice values.</param>
	/// <param name="selected">The value to select.</param>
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

	/// <summary>
	/// Window procedure for the configuration dialog; no exception crosses into user32.
	/// </summary>
	/// <param name="window">The dialog window.</param>
	/// <param name="message">The window message.</param>
	/// <param name="wParam">Message-specific parameter.</param>
	/// <param name="lParam">Message-specific parameter.</param>
	/// <returns>The message result.</returns>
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
			Output.Logger?.Error(ex.ToString());
			_ = PInvoke.DestroyWindow(window);
			return default;
		}
	}

	/// <summary>
	/// Handles dialog messages: OK applies the selections, Cancel and Close discard them.
	/// </summary>
	/// <param name="window">The dialog window.</param>
	/// <param name="message">The window message.</param>
	/// <param name="wParam">Message-specific parameter.</param>
	/// <param name="lParam">Message-specific parameter.</param>
	/// <returns>The message result.</returns>
	private static LRESULT ConfigurationWindowProcCore(HWND window, uint message, WPARAM wParam, LPARAM lParam)
	{
		switch (message)
		{
			case PInvoke.WM_COMMAND:
				switch ((MESSAGEBOX_RESULT)(wParam.Value & 0xFFFF))
				{
					case MESSAGEBOX_RESULT.IDOK:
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

						var mp4Index = (int)PInvoke.SendMessage(PInvoke.GetDlgItem(window, Mp4CodecComboId), PInvoke.CB_GETCURSEL, default, default).Value;
						if (mp4Index >= 0 && mp4Index < Mp4Codecs.Length)
						{
							Mp4Codec = Mp4Codecs[mp4Index];
						}

						var m4aIndex = (int)PInvoke.SendMessage(PInvoke.GetDlgItem(window, M4aCodecComboId), PInvoke.CB_GETCURSEL, default, default).Value;
						if (m4aIndex >= 0 && m4aIndex < M4aCodecs.Length)
						{
							M4aCodec = M4aCodecs[m4aIndex];
						}
						_ = PInvoke.DestroyWindow(window);
						return default;
					case MESSAGEBOX_RESULT.IDCANCEL:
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

	/// <summary>
	/// Plugin entry point (func_config): shows the modal configuration dialog.
	/// </summary>
	/// <remarks>
	/// A plain window with child controls and its own modal loop.
	/// DialogBoxIndirectParam with an in-memory template returned -1 and then
	/// faulted inside user32, so the template path is avoided.
	/// </remarks>
	/// <param name="hwnd">The host window, disabled while the dialog is open.</param>
	/// <param name="dllInstance">This plugin's module instance.</param>
	/// <returns>True when the dialog was shown.</returns>
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	internal static unsafe bool OpenOutputConfiguration(nint hwnd, nint dllInstance)
	{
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
						hCursor = new HCURSOR(PInvoke.LoadImage(default, PInvoke.IDC_ARROW, GDI_IMAGE_TYPE.IMAGE_CURSOR, 0, 0, IMAGE_FLAGS.LR_SHARED).Value),
						hbrBackground = PInvoke.GetSysColorBrush(SYS_COLOR_INDEX.COLOR_WINDOW),
						lpszClassName = className,
					};
					if (PInvoke.RegisterClassEx(in windowClass) == 0)
					{
						Output.Logger?.Error($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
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
					PInvoke.CW_USEDEFAULT, PInvoke.CW_USEDEFAULT, 460, 340, parent, default, instance, null);
			}

			if (dialog.IsNull)
			{
				Output.Logger?.Error($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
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
			Control("COMBOBOX", "", (WINDOW_STYLE)PInvoke.CBS_DROPDOWNLIST | WINDOW_STYLE.WS_VSCROLL | WINDOW_STYLE.WS_TABSTOP, 160, 16, 240, 200, VideoQualityComboId);
			Control("STATIC", "音声品質", default, 20, 64, 120, 24, -1);
			Control("COMBOBOX", "", (WINDOW_STYLE)PInvoke.CBS_DROPDOWNLIST | WINDOW_STYLE.WS_VSCROLL | WINDOW_STYLE.WS_TABSTOP, 160, 60, 240, 200, AudioQualityComboId);
			Control("STATIC", "MP4 形式", default, 20, 108, 120, 24, -1);
			Control("COMBOBOX", "", (WINDOW_STYLE)PInvoke.CBS_DROPDOWNLIST | WINDOW_STYLE.WS_VSCROLL | WINDOW_STYLE.WS_TABSTOP, 160, 104, 240, 200, Mp4CodecComboId);
			Control("STATIC", "M4A 形式", default, 20, 152, 120, 24, -1);
			Control("COMBOBOX", "", (WINDOW_STYLE)PInvoke.CBS_DROPDOWNLIST | WINDOW_STYLE.WS_VSCROLL | WINDOW_STYLE.WS_TABSTOP, 160, 148, 240, 200, M4aCodecComboId);
			Control("BUTTON", "ハードウェア アクセラレーション", (WINDOW_STYLE)PInvoke.BS_AUTOCHECKBOX | WINDOW_STYLE.WS_TABSTOP, 20, 196, 360, 24, HardwareAccelerationCheckId);
			Control("BUTTON", "OK", (WINDOW_STYLE)PInvoke.BS_DEFPUSHBUTTON | WINDOW_STYLE.WS_TABSTOP, 180, 256, 100, 28, (int)MESSAGEBOX_RESULT.IDOK);
			Control("BUTTON", "キャンセル", WINDOW_STYLE.WS_TABSTOP, 300, 256, 100, 28, (int)MESSAGEBOX_RESULT.IDCANCEL);

			AddComboItems(dialog, VideoQualityComboId, VideoQualityNames, VideoQualities, VideoQuality);
			AddComboItems(dialog, AudioQualityComboId, AudioQualityNames, AudioQualities, AudioQuality);
			AddComboItems(dialog, Mp4CodecComboId, Mp4CodecNames, Mp4Codecs, Mp4Codec);
			AddComboItems(dialog, M4aCodecComboId, M4aCodecNames, M4aCodecs, M4aCodec);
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
			Output.Logger?.Error(ex.ToString());
			return false;
		}
	}
}
