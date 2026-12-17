using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.System;

namespace yurisex;

public sealed class FovKeybind
{
    public int VkCode;
    public string KeyName = "None";
    public bool IsToggle;
    public float TargetFov = 90.0f;
    public bool WasPressed;
    public bool ToggleState;
}

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly MemoryReader _mem = new();
    private CVarPointers _cvars = new();
    private ulong _vpAddr;
    private bool _vpIsViewMatrix;
    private volatile bool _vpScanning;
    private volatile bool _cvarScanning;
    private volatile bool _reattaching;
    private int _vpInvalidTicks;
    private int _lobbyPollTicks;

    private readonly SpeedoLayeredHud _hud = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<float> _speedHistory = new();
    private readonly List<FovKeybind> _keybinds = new();
    private int _waitingBindIdx = -1;

    private float _smoothFov = -1f;
    private float _lastUiFov = -1f;
    private float _prevX, _prevY, _prevZ;
    private bool _hasPrevPos;
    private long _prevTicks;
    private float _smoothH;
    private System.Drawing.Color _hudColor = System.Drawing.ColorTranslator.FromHtml("#FFFFFF");
    private int _hudX = 1150, _hudY = 1310, _hudW = 260, _hudH = 95;
    private bool _uiReady;

    private readonly string _exeDir = AppDomain.CurrentDomain.BaseDirectory;
    private string _activeProfile = "";

    public MainWindow()
    {
        InitializeComponent();
        ComputeDefaultHudPosition();
        HudBoundsText.Text = $"Bounds: {_hudX}, {_hudY} ({_hudW} × {_hudH})";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 640));

        string bgsDir = Path.Combine(_exeDir, "Assets", "bgs");
        if (Directory.Exists(bgsDir))
        {
            var files = Directory.GetFiles(bgsDir, "*.jpg");
            if (files.Length > 0)
            {
                string pick = files[Random.Shared.Next(files.Length)];
                BgImage.Source = new BitmapImage(new Uri(pick));
            }
        }

        _uiReady = true;

        _hud.BoundsChanged += (left, top, width, height) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _hudX = left; _hudY = top; _hudW = width; _hudH = height;
                HudBoundsText.Text = $"Bounds: {_hudX}, {_hudY} ({_hudW} × {_hudH})";
            });
        };
        _hud.SetBoundsFromUi(_hudX, _hudY, _hudW, _hudH);
        _hud.SetVisible(true);

        RefreshProfiles();
        LoadLatestSession();

        Closed += (_, _) =>
        {
            _timer.Stop();
            AutoSaveActive();
            RestoreGameDefaults();
            _hud.Dispose();
            _mem.Dispose();
        };

        _timer.Tick += OnTick;
        _timer.Start();

        _ = InitProcessAsync();
    }

    private async Task InitProcessAsync()
    {
        if (_reattaching) return;
        _reattaching = true;
        CvarStatusText.Text = "CVars: Waiting for Overwatch...";
        VpStatusText.Text = "ViewMatrix: Waiting for Overwatch...";
        await Task.Run(() =>
        {
            while (!_mem.Attach("Overwatch"))
                System.Threading.Thread.Sleep(1000);
        });
        _reattaching = false;

        await ScanCvarsAsync();
        if (AutoScanVpCheck.IsOn) await ScanVpAsync();
    }

    private async Task ScanCvarsAsync()
    {
        if (_cvarScanning || !_mem.IsValid) return;
        _cvarScanning = true;
        CvarStatusText.Text = "CVars: Scanning...";
        _cvars = await Task.Run(() => _mem.ResolveCVars());
        CvarStatusText.Text = $"CVars: {_cvars.Status}";
        FovPtrText.Text = $"Pointer: 0x{_cvars.FovPtr:X}";

        bool hasSavedCfg = (!string.IsNullOrEmpty(_activeProfile) && File.Exists(Path.Combine(_exeDir, _activeProfile + ".ini"))) ||
                           File.Exists(Path.Combine(_exeDir, "_autosave.ini"));
        _uiReady = false;
        if (hasSavedCfg)
        {
            if (_cvars.FovPtr != 0)
            {
                _smoothFov = (float)BaseFovSlider.Value;
                _mem.WriteFloat(_cvars.FovPtr, _smoothFov);
            }
            if (_cvars.NearZPtr != 0)
                _mem.WriteFloat(_cvars.NearZPtr, HideVmCheck.IsOn ? 100.0f : _cvars.DefaultNearZ);
            if (_cvars.FogPtr != 0)
                _mem.WriteByte(_cvars.FogPtr, DisableFogCheck.IsOn ? (byte)0 : _cvars.DefaultFogByte);
        }
        else
        {
            if (_cvars.FovPtr != 0)
            {
                float curFov = _mem.ReadFloat(_cvars.FovPtr);
                if (!float.IsNaN(curFov) && curFov >= 60f && curFov <= 160f)
                {
                    BaseFovSlider.Value = curFov;
                    _smoothFov = curFov;
                }
            }
            if (_cvars.NearZPtr != 0)
            {
                float curNz = _mem.ReadFloat(_cvars.NearZPtr);
                HideVmCheck.IsOn = !float.IsNaN(curNz) && curNz > 1.0f;
            }
            if (_cvars.FogPtr != 0)
                DisableFogCheck.IsOn = _mem.ReadByte(_cvars.FogPtr) == 0;
        }
        if (_cvars.VmXPtr != 0)
        {
            VmXSlider.Value = _mem.ReadFloat(_cvars.VmXPtr);
            VmYSlider.Value = _mem.ReadFloat(_cvars.VmYPtr);
            VmZSlider.Value = _mem.ReadFloat(_cvars.VmZPtr);
            VmYawSlider.Value = _mem.ReadFloat(_cvars.VmYawPtr);
            VmPitchSlider.Value = _mem.ReadFloat(_cvars.VmPitchPtr);
            VmRollSlider.Value = _mem.ReadFloat(_cvars.VmRollPtr);
            UpdateVmLabels();
        }
        _uiReady = true;
        _cvarScanning = false;
    }

    private async Task ScanVpAsync()
    {
        if (_vpScanning || !_mem.IsValid) return;
        _vpScanning = true;
        VpStatusText.Text = "ViewMatrix: Scanning...";
        VpProgressRing.IsActive = true;
        VpProgressRing.Visibility = Visibility.Visible;
        bool isRaw = false;
        ulong found = await Task.Run(() => _mem.AutoFindViewMatrixFast(out isRaw));
        if (found != 0)
        {
            _vpAddr = found;
            _vpIsViewMatrix = isRaw;
        }
        _vpScanning = false;
        VpProgressRing.IsActive = false;
        VpProgressRing.Visibility = Visibility.Collapsed;
        VpStatusText.Text = _vpAddr != 0
            ? $"ViewMatrix: 0x{_vpAddr:X}"
            : (_mem.HasCachedCameraStubs ? "ViewMatrix: In lobby / waiting for match..." : "ViewMatrix: Not found (enter match)");
    }

    private void OnTick(object? sender, object e)
    {
        if (_reattaching) return;
        if (!_mem.IsProcessAlive())
        {
            _mem.Dispose();
            _cvars = new CVarPointers();
            _vpAddr = 0;
            _hasPrevPos = false;
            _smoothH = 0;
            _smoothFov = -1f;
            _lastUiFov = -1f;
            FovPtrText.Text = "Pointer: 0x0";
            _ = InitProcessAsync();
            return;
        }

        if (_waitingBindIdx >= 0 && _waitingBindIdx < _keybinds.Count)
        {
            for (int k = 1; k < 256; k++)
            {
                if ((GetAsyncKeyState(k) & 0x8000) != 0)
                {
                    _keybinds[_waitingBindIdx].VkCode = k;
                    _keybinds[_waitingBindIdx].KeyName = ((VirtualKey)k).ToString();
                    _waitingBindIdx = -1;
                    RebuildKeybindsUi();
                    break;
                }
            }
        }

        if (_cvars.FovPtr != 0)
        {
            float curFov = _mem.ReadFloat(_cvars.FovPtr);
            if (!float.IsNaN(curFov) && curFov >= 10f && curFov <= 200f)
            {
                if (MathF.Abs(curFov - _lastUiFov) > 0.05f)
                {
                    _lastUiFov = curFov;
                    LiveFovText.Text = $"{curFov:F1}°";
                }
                float targetFov = (float)BaseFovSlider.Value;
                foreach (var kb in _keybinds)
                {
                    if (kb.VkCode == 0) continue;
                    bool down = (GetAsyncKeyState(kb.VkCode) & 0x8000) != 0;
                    if (kb.IsToggle)
                    {
                        if (down && !kb.WasPressed) kb.ToggleState = !kb.ToggleState;
                        kb.WasPressed = down;
                        if (kb.ToggleState) targetFov = kb.TargetFov;
                    }
                    else if (down) targetFov = kb.TargetFov;
                }

                if (_smoothFov < 0) _smoothFov = curFov;
                if (SmoothFovCheck.IsOn)
                    _smoothFov += (targetFov - _smoothFov) * Math.Min((float)SmoothSpeedSlider.Value * 0.016f, 1.0f);
                else
                    _smoothFov = targetFov;

                if (MathF.Abs(curFov - _smoothFov) > 0.01f)
                    _mem.WriteFloat(_cvars.FovPtr, _smoothFov);
            }
        }

        if (_vpAddr != 0)
        {
            var raw = _mem.ReadBytes(_vpAddr, 64);
            bool validVp = false;
            if (raw != null)
            {
                var m = new float[16];
                Buffer.BlockCopy(raw, 0, m, 0, 64);
                float cx = 0, cy = 0, cz = 0;
                bool posOk = _vpIsViewMatrix
                    ? MemoryReader.CalcWorldPosFromViewMatrix(m, out cx, out cy, out cz)
                    : MemoryReader.CalcWorldPosFromVP(m, out cx, out cy, out cz);
                if (posOk)
                {
                    validVp = true;
                    _vpInvalidTicks = 0;
                    long now = Stopwatch.GetTimestamp();
                    if (_hasPrevPos && now > _prevTicks)
                    {
                        float dt = (float)(now - _prevTicks) / Stopwatch.Frequency;
                        if (dt > 0.001f && dt < 0.5f)
                        {
                            float dx = cx - _prevX, dz = cz - _prevZ;
                            float instH = MathF.Sqrt(dx * dx + dz * dz) / dt;
                            if (instH < 60f)
                            {
                                float alpha = (float)EmaSlider.Value;
                                _smoothH = (1f - alpha) * _smoothH + alpha * instH;
                            }
                        }
                    }
                    _prevX = cx; _prevY = cy; _prevZ = cz;
                    _prevTicks = now;
                    _hasPrevPos = true;
                }
            }
            if (!validVp && !_vpScanning && ++_vpInvalidTicks > 30)
            {
                _vpInvalidTicks = 0;
                _vpAddr = 0;
                _hasPrevPos = false;
                _smoothH = 0;
                if (_mem.HasCachedCameraStubs)
                    VpStatusText.Text = "ViewMatrix: In lobby / waiting for match...";
                else
                    _ = ScanVpAsync();
            }
        }
        else if (!_vpScanning && AutoScanVpCheck.IsOn && _mem.HasCachedCameraStubs && ++_lobbyPollTicks >= 15)
        {
            _lobbyPollTicks = 0;
            ulong found = _mem.TryResolveCameraFromCachedStubs(out bool isRaw);
            if (found != 0)
            {
                _vpAddr = found;
                _vpIsViewMatrix = isRaw;
                _vpInvalidTicks = 0;
                _hasPrevPos = false;
                VpStatusText.Text = $"ViewMatrix: 0x{_vpAddr:X}";
            }
        }

        _speedHistory.Add(_smoothH);
        while (_speedHistory.Count > 120) _speedHistory.RemoveAt(0);

        _hud.SetVisible(SpeedoEnableCheck.IsOn);
        if (SpeedoEnableCheck.IsOn)
        {
            _hud.Render(
                _smoothH,
                SpeedoTextCheck.IsOn, SpeedoGraphCheck.IsOn,
                _speedHistory, (float)GraphMaxSlider.Value,
                BgAlphaSlider.Value, _hudColor,
                TextAlignCombo.SelectedIndex, (float)FontSizeSlider.Value,
                _vpScanning, _vpAddr != 0
            );
        }
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_uiReady || args.SelectedItem is not NavigationViewItem item) return;
        string tag = item.Tag?.ToString() ?? "camera";
        PageCamera.Visibility = tag == "camera" ? Visibility.Visible : Visibility.Collapsed;
        PageViewmodel.Visibility = tag == "viewmodel" ? Visibility.Visible : Visibility.Collapsed;
        PageSpeedo.Visibility = tag == "speedo" ? Visibility.Visible : Visibility.Collapsed;
        PageKeybinds.Visibility = tag == "keybinds" ? Visibility.Visible : Visibility.Collapsed;
        PageProfiles.Visibility = tag == "profiles" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BaseFovSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) { }
    private void SmoothSpeedSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_uiReady) SmoothSpeedLabel.Text = $"Smooth Speed: {SmoothSpeedSlider.Value:F1}";
    }

    private async void RescanCvars_Click(object sender, RoutedEventArgs e) => await ScanCvarsAsync();
    private async void RescanVp_Click(object sender, RoutedEventArgs e) => await ScanVpAsync();

    private void HideVm_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (_cvars.NearZPtr != 0)
            _mem.WriteFloat(_cvars.NearZPtr, HideVmCheck.IsOn ? 100.0f : _cvars.DefaultNearZ);
    }

    private void DisableFog_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (_cvars.FogPtr != 0)
            _mem.WriteByte(_cvars.FogPtr, DisableFogCheck.IsOn ? (byte)0 : _cvars.DefaultFogByte);
    }

    private void UpdateVmLabels()
    {
        VmXLabel.Text = $"Offset X: {VmXSlider.Value:F3}";
        VmYLabel.Text = $"Offset Y: {VmYSlider.Value:F3}";
        VmZLabel.Text = $"Offset Z: {VmZSlider.Value:F3}";
        VmYawLabel.Text = $"Yaw: {VmYawSlider.Value:F3}";
        VmPitchLabel.Text = $"Pitch: {VmPitchSlider.Value:F3}";
        VmRollLabel.Text = $"Roll: {VmRollSlider.Value:F3}";
    }

    private void VmSlider_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateVmLabels();
        if (_cvars.VmXPtr != 0) _mem.WriteFloat(_cvars.VmXPtr, (float)VmXSlider.Value);
        if (_cvars.VmYPtr != 0) _mem.WriteFloat(_cvars.VmYPtr, (float)VmYSlider.Value);
        if (_cvars.VmZPtr != 0) _mem.WriteFloat(_cvars.VmZPtr, (float)VmZSlider.Value);
        if (_cvars.VmYawPtr != 0) _mem.WriteFloat(_cvars.VmYawPtr, (float)VmYawSlider.Value);
        if (_cvars.VmPitchPtr != 0) _mem.WriteFloat(_cvars.VmPitchPtr, (float)VmPitchSlider.Value);
        if (_cvars.VmRollPtr != 0) _mem.WriteFloat(_cvars.VmRollPtr, (float)VmRollSlider.Value);
    }

    private void ResetVm_Click(object sender, RoutedEventArgs e)
    {
        _uiReady = false;
        VmXSlider.Value = VmYSlider.Value = VmZSlider.Value = 0;
        VmYawSlider.Value = VmPitchSlider.Value = VmRollSlider.Value = 0;
        _uiReady = true;
        UpdateVmLabels();
        if (_cvars.VmXPtr != 0) _mem.WriteFloat(_cvars.VmXPtr, 0);
        if (_cvars.VmYPtr != 0) _mem.WriteFloat(_cvars.VmYPtr, 0);
        if (_cvars.VmZPtr != 0) _mem.WriteFloat(_cvars.VmZPtr, 0);
        if (_cvars.VmYawPtr != 0) _mem.WriteFloat(_cvars.VmYawPtr, 0);
        if (_cvars.VmPitchPtr != 0) _mem.WriteFloat(_cvars.VmPitchPtr, 0);
        if (_cvars.VmRollPtr != 0) _mem.WriteFloat(_cvars.VmRollPtr, 0);
    }

    private void SpeedoDrag_Toggled(object sender, RoutedEventArgs e)
    {
        if (_uiReady) _hud.SetDragUnlocked(SpeedoDragCheck.IsOn);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            try
            {
                _hudColor = System.Drawing.ColorTranslator.FromHtml(hex);
                HexColorBox.Text = hex;
            }
            catch { }
        }
    }

    private void ApplyHexColor_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string hex = HexColorBox.Text.Trim();
            if (!hex.StartsWith("#")) hex = "#" + hex;
            _hudColor = System.Drawing.ColorTranslator.FromHtml(hex);
        }
        catch { }
    }

    private void ComputeDefaultHudPosition()
    {
        int sw = Math.Max(640, GetSystemMetrics(0));
        int sh = Math.Max(480, GetSystemMetrics(1));
        _hudW = 260;
        _hudH = 95;
        _hudX = (sw - _hudW) / 2;
        _hudY = Math.Max(0, (int)(sh * 0.80) - _hudH / 2);
    }

    private void CenterX_Click(object sender, RoutedEventArgs e)
    {
        _hudX = GetSystemMetrics(0) / 2 - _hudW / 2;
        _hud.SetBoundsFromUi(_hudX, _hudY, _hudW, _hudH);
        HudBoundsText.Text = $"Bounds: {_hudX}, {_hudY} ({_hudW} × {_hudH})";
    }

    private void CenterY_Click(object sender, RoutedEventArgs e)
    {
        _hudY = GetSystemMetrics(1) / 2 - _hudH / 2;
        _hud.SetBoundsFromUi(_hudX, _hudY, _hudW, _hudH);
        HudBoundsText.Text = $"Bounds: {_hudX}, {_hudY} ({_hudW} × {_hudH})";
    }

    private void SpeedoLayout_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_uiReady) return;
        FontSizeLabel.Text = $"Font Size: {FontSizeSlider.Value:F0} px";
        GraphMaxLabel.Text = $"Graph Max: {GraphMaxSlider.Value:F1} u";
        EmaLabel.Text = $"Smoothing (EMA): {EmaSlider.Value:F2}";
        BgAlphaLabel.Text = $"BG Opacity: {BgAlphaSlider.Value:F2}";
    }

    private void AddKeybind_Click(object sender, RoutedEventArgs e)
    {
        _keybinds.Add(new FovKeybind());
        RebuildKeybindsUi();
    }

    private void RebuildKeybindsUi()
    {
        KeybindsPanel.Children.Clear();
        for (int i = 0; i < _keybinds.Count; i++)
        {
            int idx = i;
            var kb = _keybinds[i];
            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1)
            };
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bindBtn = new Button { Content = _waitingBindIdx == idx ? "Press key..." : $"[ {kb.KeyName} ]", HorizontalAlignment = HorizontalAlignment.Stretch };
            bindBtn.Click += (_, _) => { _waitingBindIdx = idx; RebuildKeybindsUi(); };
            Grid.SetColumn(bindBtn, 0);

            var togSw = new ToggleSwitch { IsOn = kb.IsToggle, OnContent = "Toggle", OffContent = "Hold", MinWidth = 0 };
            togSw.Toggled += (_, _) => { kb.IsToggle = togSw.IsOn; if (!kb.IsToggle) kb.ToggleState = false; };
            Grid.SetColumn(togSw, 1);

            var fovSld = new Slider { Minimum = 60, Maximum = 160, Value = kb.TargetFov, VerticalAlignment = VerticalAlignment.Center };
            fovSld.ValueChanged += (_, args) => kb.TargetFov = (float)args.NewValue;
            Grid.SetColumn(fovSld, 2);

            var remBtn = new Button { Content = "Remove" };
            remBtn.Click += (_, _) => { _keybinds.RemoveAt(idx); _waitingBindIdx = -1; RebuildKeybindsUi(); };
            Grid.SetColumn(remBtn, 3);

            grid.Children.Add(bindBtn);
            grid.Children.Add(togSw);
            grid.Children.Add(fovSld);
            grid.Children.Add(remBtn);
            card.Child = grid;
            KeybindsPanel.Children.Add(card);
        }
    }

    private void RestoreGameDefaults()
    {
        if (!_mem.IsValid) return;
        if (_cvars.FovPtr != 0 && !float.IsNaN(_cvars.DefaultFov) && _cvars.DefaultFov >= 10f && _cvars.DefaultFov <= 200f)
            _mem.WriteFloat(_cvars.FovPtr, _cvars.DefaultFov);
        if (_cvars.FogPtr != 0)
            _mem.WriteByte(_cvars.FogPtr, _cvars.DefaultFogByte);
        if (_cvars.NearZPtr != 0 && !float.IsNaN(_cvars.DefaultNearZ))
            _mem.WriteFloat(_cvars.NearZPtr, _cvars.DefaultNearZ);
        if (_cvars.VmXPtr != 0) _mem.WriteFloat(_cvars.VmXPtr, _cvars.DefaultVmX);
        if (_cvars.VmYPtr != 0) _mem.WriteFloat(_cvars.VmYPtr, _cvars.DefaultVmY);
        if (_cvars.VmZPtr != 0) _mem.WriteFloat(_cvars.VmZPtr, _cvars.DefaultVmZ);
        if (_cvars.VmYawPtr != 0) _mem.WriteFloat(_cvars.VmYawPtr, _cvars.DefaultVmYaw);
        if (_cvars.VmPitchPtr != 0) _mem.WriteFloat(_cvars.VmPitchPtr, _cvars.DefaultVmPitch);
        if (_cvars.VmRollPtr != 0) _mem.WriteFloat(_cvars.VmRollPtr, _cvars.DefaultVmRoll);
    }

    private void RefreshRate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        int ms = RefreshRateCombo.SelectedIndex switch { 1 => 16, 2 => 8, _ => 33 };
        _timer.Interval = TimeSpan.FromMilliseconds(ms);
    }

    private async void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title = "Reset Settings?",
            Content = "Clear saved config, keybinds, and restore defaults?",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _uiReady = false;
        _activeProfile = "";
        ProfileNameBox.Text = "default";
        try { File.Delete(Path.Combine(_exeDir, "_session.ini")); } catch { }
        try { File.Delete(Path.Combine(_exeDir, "_autosave.ini")); } catch { }

        _keybinds.Clear();
        BaseFovSlider.Value = 103.0;
        SmoothFovCheck.IsOn = true;
        SmoothSpeedSlider.Value = 15.0;
        HideVmCheck.IsOn = false;
        DisableFogCheck.IsOn = false;
        SpeedoEnableCheck.IsOn = true;
        SpeedoGraphCheck.IsOn = true;
        SpeedoTextCheck.IsOn = false;
        SpeedoDragCheck.IsOn = false;
        _hud.SetDragUnlocked(false);
        ComputeDefaultHudPosition();
        _hud.SetBoundsFromUi(_hudX, _hudY, _hudW, _hudH);
        HudBoundsText.Text = $"Bounds: {_hudX}, {_hudY} ({_hudW} × {_hudH})";
        TextAlignCombo.SelectedIndex = 0;
        FontSizeSlider.Value = 13;
        GraphMaxSlider.Value = 20;
        EmaSlider.Value = 0.10;
        BgAlphaSlider.Value = 0;
        _hudColor = System.Drawing.ColorTranslator.FromHtml("#FFFFFF");
        HexColorBox.Text = "#FFFFFF";
        RefreshRateCombo.SelectedIndex = 0;
        _timer.Interval = TimeSpan.FromMilliseconds(33);
        AutoScanVpCheck.IsOn = true;
        _uiReady = true;

        RestoreGameDefaults();
        RebuildKeybindsUi();
    }

    private void SaveSessionState()
    {
        File.WriteAllText(Path.Combine(_exeDir, "_session.ini"), $"LastProfile={_activeProfile}\n");
    }

    private void AutoSaveActive()
    {
        if (!_uiReady) return;
        string target = string.IsNullOrEmpty(_activeProfile) ? "_autosave" : _activeProfile;
        SaveProfile(target);
        SaveSessionState();
    }

    private void LoadLatestSession()
    {
        string sessPath = Path.Combine(_exeDir, "_session.ini");
        string latest = "";
        if (File.Exists(sessPath))
        {
            foreach (var line in File.ReadAllLines(sessPath))
                if (line.StartsWith("LastProfile=")) latest = line[12..].Trim();
        }
        if (!string.IsNullOrEmpty(latest) && File.Exists(Path.Combine(_exeDir, latest + ".ini")))
        {
            _activeProfile = latest;
            ProfileNameBox.Text = latest;
            LoadProfile(latest);
        }
        else if (File.Exists(Path.Combine(_exeDir, "_autosave.ini")))
        {
            _activeProfile = "";
            LoadProfile("_autosave");
        }
    }

    private void CreateProfile_Click(object sender, RoutedEventArgs e)
    {
        string name = ProfileNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || name.StartsWith("_")) return;
        _activeProfile = name;
        SaveProfile(name);
        SaveSessionState();
        RefreshProfiles();
    }

    private void SaveProfile(string name)
    {
        var lines = new List<string>
        {
            $"BaseFOV={BaseFovSlider.Value.ToString(CultureInfo.InvariantCulture)}",
            $"EnableSmoothing={(SmoothFovCheck.IsOn ? 1 : 0)}",
            $"SmoothSpeed={SmoothSpeedSlider.Value.ToString(CultureInfo.InvariantCulture)}",
            $"HideViewmodel={(HideVmCheck.IsOn ? 1 : 0)}",
            $"DisableFog={(DisableFogCheck.IsOn ? 1 : 0)}",
            $"SpeedoEnabled={(SpeedoEnableCheck.IsOn ? 1 : 0)}",
            $"SpeedoShowGraph={(SpeedoGraphCheck.IsOn ? 1 : 0)}",
            $"SpeedoShowText={(SpeedoTextCheck.IsOn ? 1 : 0)}",
            $"SpeedoPosX={_hudX}",
            $"SpeedoPosY={_hudY}",
            $"SpeedoWidth={_hudW}",
            $"SpeedoHeight={_hudH}",
            $"SpeedoTextAlign={TextAlignCombo.SelectedIndex}",
            $"SpeedoFontSize={FontSizeSlider.Value.ToString(CultureInfo.InvariantCulture)}",
            $"SpeedoMaxGraph={GraphMaxSlider.Value.ToString(CultureInfo.InvariantCulture)}",
            $"SpeedoEmaAlpha={EmaSlider.Value.ToString(CultureInfo.InvariantCulture)}",
            $"SpeedoBgAlpha={BgAlphaSlider.Value.ToString(CultureInfo.InvariantCulture)}",
            $"SpeedoColor={System.Drawing.ColorTranslator.ToHtml(_hudColor)}",
            $"RefreshRateIndex={RefreshRateCombo.SelectedIndex}",
            $"AutoScanVp={(AutoScanVpCheck.IsOn ? 1 : 0)}"
        };
        foreach (var kb in _keybinds)
        {
            lines.Add("[Keybind]");
            lines.Add($"Bind={kb.VkCode}");
            lines.Add($"Toggle={(kb.IsToggle ? 1 : 0)}");
            lines.Add($"TargetFOV={kb.TargetFov.ToString(CultureInfo.InvariantCulture)}");
        }
        File.WriteAllLines(Path.Combine(_exeDir, name + ".ini"), lines);
    }

    private void LoadProfile(string name)
    {
        string path = Path.Combine(_exeDir, name + ".ini");
        if (!File.Exists(path)) return;
        _uiReady = false;
        _keybinds.Clear();
        FovKeybind? cur = null;
        foreach (var raw in File.ReadAllLines(path))
        {
            if (raw == "[Keybind]") { if (cur != null) _keybinds.Add(cur); cur = new FovKeybind(); continue; }
            int eq = raw.IndexOf('=');
            if (eq <= 0) continue;
            string k = raw[..eq], v = raw[(eq + 1)..];
            if (cur != null)
            {
                if (k == "Bind" && int.TryParse(v, out int vk)) { cur.VkCode = vk; cur.KeyName = vk == 0 ? "None" : ((VirtualKey)vk).ToString(); }
                else if (k == "Toggle" && int.TryParse(v, out int tg)) cur.IsToggle = tg != 0;
                else if (k == "TargetFOV" && float.TryParse(v, CultureInfo.InvariantCulture, out float tf)) cur.TargetFov = tf;
            }
            else
            {
                if (k == "BaseFOV" && double.TryParse(v, CultureInfo.InvariantCulture, out double bf)) BaseFovSlider.Value = bf;
                else if (k == "EnableSmoothing" && int.TryParse(v, out int es)) SmoothFovCheck.IsOn = es != 0;
                else if (k == "SmoothSpeed" && double.TryParse(v, CultureInfo.InvariantCulture, out double ss)) SmoothSpeedSlider.Value = ss;
                else if (k == "HideViewmodel" && int.TryParse(v, out int hv)) HideVmCheck.IsOn = hv != 0;
                else if (k == "DisableFog" && int.TryParse(v, out int df)) DisableFogCheck.IsOn = df != 0;
                else if (k == "SpeedoEnabled" && int.TryParse(v, out int se)) SpeedoEnableCheck.IsOn = se != 0;
                else if (k == "SpeedoShowGraph" && int.TryParse(v, out int sg)) SpeedoGraphCheck.IsOn = sg != 0;
                else if (k == "SpeedoShowText" && int.TryParse(v, out int st)) SpeedoTextCheck.IsOn = st != 0;
                else if (k == "SpeedoPosX" && int.TryParse(v, out int px)) _hudX = px;
                else if (k == "SpeedoPosY" && int.TryParse(v, out int py)) _hudY = py;
                else if (k == "SpeedoWidth" && int.TryParse(v, out int pw)) _hudW = pw;
                else if (k == "SpeedoHeight" && int.TryParse(v, out int ph)) _hudH = ph;
                else if (k == "SpeedoTextAlign" && int.TryParse(v, out int ta)) TextAlignCombo.SelectedIndex = Math.Clamp(ta, 0, 2);
                else if (k == "SpeedoFontSize" && double.TryParse(v, CultureInfo.InvariantCulture, out double fs)) FontSizeSlider.Value = fs;
                else if (k == "SpeedoMaxGraph" && double.TryParse(v, CultureInfo.InvariantCulture, out double mg)) GraphMaxSlider.Value = mg;
                else if (k == "SpeedoEmaAlpha" && double.TryParse(v, CultureInfo.InvariantCulture, out double em)) EmaSlider.Value = em;
                else if (k == "SpeedoBgAlpha" && double.TryParse(v, CultureInfo.InvariantCulture, out double ba)) BgAlphaSlider.Value = ba;
                else if (k == "SpeedoColor") { try { _hudColor = System.Drawing.ColorTranslator.FromHtml(v); } catch { } }
                else if (k == "RefreshRateIndex" && int.TryParse(v, out int rri))
                {
                    RefreshRateCombo.SelectedIndex = Math.Clamp(rri, 0, 2);
                    int ms = rri switch { 1 => 16, 2 => 8, _ => 33 };
                    _timer.Interval = TimeSpan.FromMilliseconds(ms);
                }
                else if (k == "AutoScanVp" && int.TryParse(v, out int asv)) AutoScanVpCheck.IsOn = asv != 0;
            }
        }
        if (cur != null) _keybinds.Add(cur);
        _uiReady = true;
        _hud.SetBoundsFromUi(_hudX, _hudY, _hudW, _hudH);
        HudBoundsText.Text = $"Bounds: {_hudX}, {_hudY} ({_hudW} × {_hudH})";
        FontSizeLabel.Text = $"Font Size: {FontSizeSlider.Value:F0} px";
        GraphMaxLabel.Text = $"Graph Max: {GraphMaxSlider.Value:F1} u";
        EmaLabel.Text = $"Smoothing (EMA): {EmaSlider.Value:F2}";
        BgAlphaLabel.Text = $"BG Opacity: {BgAlphaSlider.Value:F2}";
        RebuildKeybindsUi();
    }

    private void RefreshProfiles()
    {
        ProfilesPanel.Children.Clear();
        foreach (var file in Directory.GetFiles(_exeDir, "*.ini"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name == "_session" || name == "_autosave") continue;
            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(lbl, 0);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var loadBtn = new Button { Content = "Load", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            loadBtn.Click += (_, _) => { _activeProfile = name; LoadProfile(name); ProfileNameBox.Text = name; SaveSessionState(); };
            var saveBtn = new Button { Content = "Save" };
            saveBtn.Click += (_, _) => { _activeProfile = name; SaveProfile(name); SaveSessionState(); };
            var delBtn = new Button { Content = "Delete" };
            delBtn.Click += (_, _) => { if (_activeProfile == name) { _activeProfile = ""; SaveSessionState(); } File.Delete(file); RefreshProfiles(); };

            btns.Children.Add(loadBtn);
            btns.Children.Add(saveBtn);
            btns.Children.Add(delBtn);
            Grid.SetColumn(btns, 1);

            grid.Children.Add(lbl);
            grid.Children.Add(btns);
            card.Child = grid;
            ProfilesPanel.Children.Add(card);
        }
    }
}
