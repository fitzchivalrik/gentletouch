using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using Device.Net;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using GentleTouch.Interop;
using GentleTouch.Interop.DualSense;
using GentleTouch.Triggers;
using GentleTouch.UI;
using Hid.Net.Windows;
using Lumina.Excel.Sheets;
using FFXIVAction = Lumina.Excel.Sheets.Action;

namespace GentleTouch;

// TODO: Holy, does this need a refactor.
public partial class GentleTouch : IDalamudPlugin
{
    public const  string     PluginName = "GentleTouch";
    private const string     Command    = "/gentle";
    public static IPluginLog PluginLog { get; private set; } = null!;

    //NOTE (Chiv) RowId of ClassJob sheet
    private static readonly HashSet<uint> JobsWhitelist = new()
    {
        19, 20, 21, 22, 23, 24, 25, 27, 28, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42
    };

    //NOTE (Chiv) RowId of ClassJobCategory sheet
    private static readonly HashSet<uint> JobCategoryWhitelist = new()
    {
        20, 21, 22, 23, 24, 25, 26, 28, 29, 92, 96, 98, 99, 111, 112, 129, 149, 150, 180, 181, 196, 197
    };

    #region Hooks & Delegates

    // The USB rumble caller provides the HID handle, report buffer and output length.
    [Signature("E8 ?? ?? ?? ?? 8B 4B 1C 8B F8", Fallibility = Fallibility.Fallible)]
    private readonly Delegates.WriteFileHidDOutputReport? _writeFileHidDOutputReport = null;
    private readonly Hook<Delegates.UpdatePadDevice>? _updatePadDeviceHook;

    // Call sites in the HID read worker, after its Sony product checks.
    [Signature("E8 ?? ?? ?? ?? 0F B7 57 22 0F B7 4F 20 E8 ?? ?? ?? ?? 84 C0 74 61 45 84 F6",
        DetourName = nameof(ParseDualSenseRawInputReportDetour), Fallibility = Fallibility.Fallible)]
    private readonly Hook<Delegates.ParseRawInputReport>? _dualSenseReportHook = null;

    [Signature("E8 ?? ?? ?? ?? EB ?? 45 84 F6 74 ?? 48 8B 4C 24 ?? 80 39 01",
        DetourName = nameof(ParseDualShock4RawInputReportDetour), Fallibility = Fallibility.Fallible)]
    private readonly Hook<Delegates.ParseRawInputReport>? _dualShock4ReportHook = null;

    #endregion

    private readonly        IDalamudPluginInterface              _pluginInterface;
    private readonly        IClientState                        _clientState;
    private readonly        IObjectTable                        _objects;
    private readonly        IFramework                          _framework;
    private readonly        ICommandManager                     _commands;
    private readonly        ICondition                          _condition;
    private readonly        IReadOnlyCollection<ClassJob>       _jobs;
    private readonly        IReadOnlyCollection<FFXIVAction>    _allActions;
    private readonly        PriorityQueue<CooldownTrigger, int> _queue = new();
    private readonly        Configuration                       _config;
    private readonly        AetherCurrentTrigger                _aetherCurrentTrigger;
    private static readonly byte[]                              SheatheBytes = "/sheathe motion\0"u8.ToArray();
    private static readonly byte[]                              DrawBytes    = "/draw motion\0"u8.ToArray();

    private IEnumerator<VibrationPattern.Step?>? _currentEnumerator;
    private VibrationTrigger?                    _highestPriorityTrigger;

    private bool _shouldDrawConfigUi;
    private bool _isDisposed;
    private bool _noGamepadAttached;
    private bool _isDualSense;
    private bool _isDualShock4;
    private readonly IDeviceFactory _gamepadFactory = new FilterDeviceDefinition(usagePage: 0x01, label: "Gamepads")
        .CreateWindowsHidDeviceFactory();
    private Task<IEnumerable<ConnectedDeviceDefinition>>? _gamepadScan;
    private long _nextGamepadScan;
    private int _dualSenseHandle = -1;
    private int? _configuredDualSenseHandle;
    private long _lastDualSenseReport;
    private long _lastDualShock4Report;
    private byte _dualSenseOutputReportFlag0;
    private byte _dualSenseOutputReportFlag2;
    private volatile int _dualSenseExtraButtons;
    private volatile int _dualShock4ExtraButtons;

    // TODO: This is such a bandaid and needs proper state handling, if expanded
    private bool _createPressedLastReport;
    private bool _psHomePressedLastReport;

    // TODO: At the end of time, maybe this behemoth will be refactored into separate classes
    private SimulatedTriggerState _l2SimulatedTriggerState = SimulatedTriggerState.None;
    private SimulatedTriggerState _r2SimulatedTriggerState = SimulatedTriggerState.None;
    private volatile TriggerState _l2TriggerState = TriggerState.None;
    private volatile TriggerState _r2TriggerState = TriggerState.None;

#if DEBUG
        private int _rightMotorSpeed = 100;
        private int _leftMotorSpeed;
        private int _cooldownGroup = CooldownTrigger.GCDCooldownGroup;
#endif

    public unsafe GentleTouch(
        IDalamudPluginInterface pi
      , IClientState           clientState
      , IDataManager           data
      , IObjectTable           objects
      , ICommandManager        commands
      , IFramework             framework
      , ICondition             condition
      , IPluginLog             pluginLog
      , IGameInteropProvider   gameInteropProvider
    )
    {
        PluginLog = pluginLog;
        var config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        _pluginInterface     = pi;
        _clientState         = clientState;
        _commands            = commands;
        _objects             = objects;
        _framework           = framework;
        _condition           = condition;
        _config              = config;
        var actionSheet = data.GetExcelSheet<FFXIVAction>();
        foreach (var trigger in _config.CooldownTriggers)
        {
            trigger.Pattern = _config.Patterns.FirstOrDefault(p => p.Guid == trigger.PatternGuid) ??
                              new VibrationPattern();
            trigger.ActionCooldownGroup = actionSheet.TryGetRow(trigger.ActionId, out var action) && action.IsPlayerAction
                ? action.CooldownGroup : 0;
        }

        #region Hooks, Functions and Addresses

        gameInteropProvider.InitializeFromAttributes(this);
        var padVtable = PadDevice.StaticVirtualTablePointer;
        if (padVtable != null && padVtable->Update != null && _dualSenseReportHook != null)
        {
            _updatePadDeviceHook = gameInteropProvider.HookFromAddress<Delegates.UpdatePadDevice>(
                (nint)padVtable->Update, UpdatePadDeviceDetour);
        }

        #endregion

        #region Excel Data

        _jobs = data.GetExcelSheet<ClassJob>()
                    .Where(j => JobsWhitelist.Contains(j.RowId))
                    .ToArray();
        var actions = actionSheet.Where(a => a.IsPlayerAction && !a.IsPvP && a.CooldownGroup != 0 &&
                                             a.CooldownGroup != CooldownTrigger.GCDCooldownGroup);
        var gcdActions = actionSheet
                             .Where(a =>
                                  a is { IsPlayerAction: true, IsPvP: false, CooldownGroup: CooldownTrigger.GCDCooldownGroup, IsRoleAction: false }
                                  && JobCategoryWhitelist.Contains(a.ClassJobCategory.RowId))
                             .GroupBy(
                                  a => a.ClassJobCategory.RowId,
                                  (_, group) => group.First()
                              );
        _allActions = actions.Concat(gcdActions).ToArray();

        #endregion

        _aetherCurrentTrigger = AetherCurrentTrigger.CreateAetherCurrentTrigger(
            () => _config.MaxAetherCurrentSenseDistanceSquared, _objects);
        _commands.AddHandler(Command, new CommandInfo((cmd, args) =>
        {
            if (args == "r")
            {
                PluginLog.Debug("Manual refresh of DualSense state.");
                UpdateDualSenseState();
            } else
            {
                _shouldDrawConfigUi = !_shouldDrawConfigUi;
            }
        })
        {
            HelpMessage = "Open GentleTouch configuration menu.", ShowInHelp = true
        });

        _updatePadDeviceHook?.Enable();
        _dualSenseReportHook?.Enable();
        _dualShock4ReportHook?.Enable();
        _pluginInterface.UiBuilder.OpenMainUi += OnOpenConfigUi;
        _pluginInterface.UiBuilder.OpenConfigUi += OnOpenConfigUi;
        _framework.Update += CheckForGamepads;
        _clientState.Login += OnLogin;
        _clientState.Logout += OnClientLogout;

        if (_clientState.IsLoggedIn)
        {
            OnLogin();
        }
    }

    private void CheckForGamepads(IFramework framework)
    {
        if (_gamepadScan is { IsCompleted: true })
        {
            if (_gamepadScan.IsCompletedSuccessfully)
            {
                var gamepads = _gamepadScan.Result.Where(device => device.Usage == 0x05).ToArray();
                _noGamepadAttached = gamepads.Length == 0;
                _isDualSense = HasSingleUsbPad(gamepads, 0xCE6, 0xDF2);
                _isDualShock4 = HasSingleUsbPad(gamepads, 0x5C4, 0x9CC);
            }
            else if (_gamepadScan.Exception is { } error)
            {
                PluginLog.Warning(error, "Could not enumerate connected gamepads.");
            }
            _gamepadScan = null;
        }

        var now = Environment.TickCount64;
        if (_gamepadScan == null && now >= _nextGamepadScan)
        {
            _gamepadScan = Task.Run(() => _gamepadFactory.GetConnectedDeviceDefinitionsAsync());
            _nextGamepadScan = now + 2_000;
        }

        var dualSenseHandle = GetDualSenseHandle();
        if (dualSenseHandle != _configuredDualSenseHandle) UpdateDualSenseState();

        if (!_clientState.IsLoggedIn) return;
        var buttons = dualSenseHandle.HasValue ? _dualSenseExtraButtons
            : _isDualShock4 && now - Volatile.Read(ref _lastDualShock4Report) <= 1_000 ? _dualShock4ExtraButtons : 0;
        PsExtraButtons((buttons & 1) != 0, (buttons & 2) != 0);
    }

    private static bool HasSingleUsbPad(IEnumerable<ConnectedDeviceDefinition> gamepads, uint product, uint otherProduct)
        => gamepads.Where(device => device.VendorId == 0x54C &&
            (device.ProductId == product || device.ProductId == otherProduct)).ToArray() is [{ ReadBufferSize: InputReport.SizeUsb }];

    private void OnClientLogout(int type, int code) => OnLogout();

    private void OnLogout()
    {
        _pluginInterface.UiBuilder.Draw         -= DrawUi;
        _framework.Update                       -= FrameworkOutOfCombatUpdate;
        _framework.Update                       -= FrameworkInCombatUpdate;
        _framework.Update                       -= FrameworkInCombatPauseUpdate;
        if (!_noGamepadAttached) SetControllerState(0, 0);
        _createPressedLastReport = false;
        _psHomePressedLastReport = false;
        _currentEnumerator?.Dispose();
        _currentEnumerator      = null;
        _highestPriorityTrigger = null;
        _queue.Clear();
    }

    private void OnLogin()
    {
        _pluginInterface.UiBuilder.Draw         += DrawUi;
        _framework.Update                       += FrameworkOutOfCombatUpdate;
        UpdateDualSenseState();
    }

    private void FrameworkInCombatUpdate(IFramework framework)
    {
        if (!_condition[ConditionFlag.InCombat]
            || _condition[ConditionFlag.Unconscious]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _noGamepadAttached
            || _objects.LocalPlayer is not { } localPlayer)
        {
            ResetQueueAndTriggers();
            _framework.Update += FrameworkOutOfCombatUpdate;
            _framework.Update -= FrameworkInCombatUpdate;
            return;
        }

        var weaponSheathed = _config.NoVibrationWithSheathedWeapon &&
                             !localPlayer.IsStatus(StatusFlags.WeaponOut);
        if (weaponSheathed)
        {
            SetControllerState(0, 0);
            _framework.Update += FrameworkInCombatPauseUpdate;
            _framework.Update -= FrameworkInCombatUpdate;
            return;
        }

        var casting = _config.NoVibrationDuringCasting &&
                      localPlayer.IsStatus(StatusFlags.IsCasting);
        if (casting)
        {
            SetControllerState(0, 0);
            _framework.Update += FrameworkInCombatPauseUpdate;
            _framework.Update -= FrameworkInCombatUpdate;
            return;
        }

        EnqueueCooldownTriggers(localPlayer);
        UpdateHighestPriorityTrigger();
        CheckAndVibrate();
    }

    private void FrameworkInCombatPauseUpdate(IFramework framework)
    {
        if (!_condition[ConditionFlag.InCombat]
            || _condition[ConditionFlag.Unconscious]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _noGamepadAttached
            || _objects.LocalPlayer is not { } localPlayer)
        {
            ResetQueueAndTriggers();
            _framework.Update += FrameworkOutOfCombatUpdate;
            _framework.Update -= FrameworkInCombatPauseUpdate;
            return;
        }

        var weaponSheathed = _config.NoVibrationWithSheathedWeapon &&
                             !localPlayer.IsStatus(StatusFlags.WeaponOut);
        if (weaponSheathed)
        {
            return;
        }

        var casting = _config.NoVibrationDuringCasting &&
                      localPlayer.IsStatus(StatusFlags.IsCasting);
        if (casting)
        {
            return;
        }

        _framework.Update += FrameworkInCombatUpdate;
        _framework.Update -= FrameworkInCombatPauseUpdate;
    }

    private void ResetQueueAndTriggers()
    {
        _queue.Clear();
        _highestPriorityTrigger = null;
        _currentEnumerator?.Dispose();
        _currentEnumerator = null;
        foreach (var ct in _config.CooldownTriggers)
        {
            ct.ShouldBeTriggered = false;
        }

        SetControllerState(0, 0);
    }

    private void CheckAndVibrate()
    {
        if (_currentEnumerator is null) return;
        if (_currentEnumerator.MoveNext())
        {
            var s = _currentEnumerator.Current;
            if (s is not null)
            {
                SetControllerState(s.LeftMotorPercentage, s.RightMotorPercentage);
            }
        } else
        {
            SetControllerState(0, 0);
            _currentEnumerator.Dispose();
            _currentEnumerator      = null;
            _highestPriorityTrigger = null;
        }
    }

    private void UpdateHighestPriorityTrigger()
    {
        if (!_queue.TryPeek(out _, out var priority)) return;
        if ((_highestPriorityTrigger?.Priority ?? int.MaxValue) <= priority) return;
        if (_highestPriorityTrigger?.Pattern.Infinite ?? false) _highestPriorityTrigger.ShouldBeTriggered = true;
        _currentEnumerator?.Dispose();
        _highestPriorityTrigger = _queue.Dequeue();
        _currentEnumerator      = _highestPriorityTrigger.GetEnumerator();
        SetControllerState(0, 0);
    }

    private unsafe void EnqueueCooldownTriggers(IPlayerCharacter localPlayer)
    {
        var currentJobId = localPlayer.ClassJob.RowId;
        var actionManager = ActionManager.Instance();
        if (actionManager == null) return;

        foreach (var t in _config.CooldownTriggers)
        {
            if (t.JobId != currentJobId || t.ActionCooldownGroup <= 0) continue;
            var recast = actionManager->GetRecastGroupDetail(t.ActionCooldownGroup - 1);
            var charges = ActionManager.GetMaxCharges(t.ActionId, localPlayer.Level);
            if (recast == null || charges == 0) continue;
            var total = recast->Total / charges;
            var elapsed = recast->Elapsed;
            // Check for all triggers _in_ cooldown state and set ShouldBeTriggered to true
            // -> We want them to be triggered when leaving the cooldown state!

            // NOTE 0.5s seems to work even with ping > 500ms.
            // Eyeballing reaction time into it, presses should come at most ~0.35s before
            // end, which works for queuing.

            if (total - MathF.Min(elapsed, total) > 0.5f)
            {
                if (_highestPriorityTrigger == t)
                {
                    // NOTE: Memory leak if not disposed, should exist if _highestPriorityTrigger is set
                    _currentEnumerator!.Dispose();
                    _currentEnumerator      = null;
                    _highestPriorityTrigger = null;
                    SetControllerState(0, 0);
                }

                t.ShouldBeTriggered = true;
            }
            // Check for all triggers _not_ in cooldown state. If they ShouldBeTriggered (meaning, there were in
            // cooldown state prior), add them to the queue.
            else if (t.ShouldBeTriggered)
            {
                t.ShouldBeTriggered = false;
                _queue.Enqueue(t, t.Priority);
            }
        }
    }

    private void FrameworkOutOfCombatUpdate(IFramework framework)
    {
        if (_condition[ConditionFlag.Unconscious]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _noGamepadAttached)
        {
            return;
        }

        var inCombat = _condition[ConditionFlag.InCombat];
        if (!inCombat)
        {
            switch (_config.SenseAetherCurrents)
            {
                case true when _currentEnumerator is null:
                    _currentEnumerator = _aetherCurrentTrigger.GetEnumerator();
                    break;
                case false when _currentEnumerator is not null && _currentEnumerator == _aetherCurrentTrigger.GetEnumerator():
                    _currentEnumerator = null;
                    SetControllerState(0, 0);
                    break;
            }

            // NOTE (Chiv) Invariant: Combat triggers are cleared
            CheckAndVibrate();
            return;
        }

        if (_objects.LocalPlayer is not { } localPlayer)
        {
            return;
        }

        var weaponSheathed = _config.NoVibrationWithSheathedWeapon &&
                             !localPlayer.IsStatus(StatusFlags.WeaponOut);
        if (weaponSheathed) return;
        var casting = _config.NoVibrationDuringCasting &&
                      localPlayer.IsStatus(StatusFlags.IsCasting);
        if (casting) return;
        _currentEnumerator = null;
        SetControllerState(0, 0);
        _framework.Update += FrameworkInCombatUpdate;
        _framework.Update -= FrameworkOutOfCombatUpdate;
    }

    private int? GetDualSenseHandle()
    {
        if (!_isDualSense || Environment.TickCount64 - Volatile.Read(ref _lastDualSenseReport) > 1_000) return null;
        var handle = Volatile.Read(ref _dualSenseHandle);
        return handle >= 0 ? handle : null;
    }

    private unsafe void SetControllerState(int leftMotorPercentage, int rightMotorPercentage)
    {
        if (GetDualSenseHandle() is { } handle && _writeFileHidDOutputReport != null)
        {
            var isReset = leftMotorPercentage == 0 && rightMotorPercentage == 0;
            var report = new OutputReportUSB { Id = OutputReportUSB.IdUsb };
            report.reportCommon.Flag0 = isReset ? (byte)0 : _dualSenseOutputReportFlag0;
            report.reportCommon.Flag2 = isReset ? (byte)0 : _dualSenseOutputReportFlag2;
            report.reportCommon.MotorRight = (byte)(0xFF * (rightMotorPercentage / 100f));
            report.reportCommon.MotorLeft = (byte)(0xFF * (leftMotorPercentage / 100f));
            if (_writeFileHidDOutputReport(handle, &report, OutputReportUSB.Size) == 0) return;
        }
        DefaultControllerSetState(leftMotorPercentage, rightMotorPercentage);
    }

    private static unsafe void DefaultControllerSetState(int leftMotorPercentage, int rightMotorPercentage)
    {
        var devices = InputDeviceManager.Instance();
        if (devices != null && devices->PadDevice != null)
        {
            devices->PadDevice->SetVibration(rightMotorPercentage, leftMotorPercentage);
        }
    }

    private void UpdateDualSenseState()
    {
        _configuredDualSenseHandle = GetDualSenseHandle();
        if (_configuredDualSenseHandle is not { } handle || _writeFileHidDOutputReport == null) return;
        if (_config.LegacyDualSenseVibrations)
        {
            _dualSenseOutputReportFlag0 = (byte)(OutputReportFlag0.HapticsSelect | OutputReportFlag0.CompatibleVibration);
            _dualSenseOutputReportFlag2 = 0x00;
        } else
        {
            _dualSenseOutputReportFlag0 = (byte)OutputReportFlag0.HapticsSelect;
            _dualSenseOutputReportFlag2 = (byte)OutputReportFlag2.CompatibleVibration2;
        }

        unsafe
        {
            var report = stackalloc OutputReportUSB[1];
            *report = new OutputReportUSB { Id = OutputReportUSB.IdUsb };
            report->reportCommon.Flag0 = (byte)(OutputReportFlag0.AdapterTriggerR2Select | OutputReportFlag0.AdapterTriggerL2Select);
            if (_config.TurnLightBarOn)
            {
                report->reportCommon.Flag1               = (byte)OutputReportFlag1.LightbarControlEnable;
                report->reportCommon.LightBarColourRed   = (byte)_config.LightBarColour.X;
                report->reportCommon.LightBarColourGreen = (byte)_config.LightBarColour.Y;
                report->reportCommon.LightBarColourBlue  = (byte)_config.LightBarColour.Z;
            }

            if (_config.SetDualSenseAdaptiveTrigger)
            {
#if DEBUG
                PluginLog.Debug($"TriggerL2 Position {(byte)(_config.TriggerL2StartPosition / 100f * byte.MaxValue)}," +
                                $" TriggerL2 Force {(byte)(_config.TriggerL2ForceOrEndPosition / 100f * byte.MaxValue)}");
                PluginLog.Debug($"TriggerR2 Position {(byte)(_config.TriggerR2StartPosition / 100f * byte.MaxValue)}," +
                                $" TriggerR2 Force {(byte)(_config.TriggerR2ForceOrEndPosition / 100f * byte.MaxValue)}");
#endif
                report->reportCommon.TriggerL2[0] = (byte)_config.DualSenseAdaptiveTriggerType;
                report->reportCommon.TriggerR2[0] = (byte)_config.DualSenseAdaptiveTriggerType;
                switch (_config.DualSenseAdaptiveTriggerType)
                {
                    case AdaptiveTriggerEffectType.Default:
                        break;
                    case AdaptiveTriggerEffectType.ContinuousResistance:
                    case AdaptiveTriggerEffectType.SectionResistance:
                        report->reportCommon.TriggerL2[1] = (byte)(_config.TriggerL2StartPosition / 100f * byte.MaxValue);
                        report->reportCommon.TriggerL2[2] = (byte)(_config.TriggerL2ForceOrEndPosition / 100f * byte.MaxValue);
                        report->reportCommon.TriggerR2[1] = (byte)(_config.TriggerR2StartPosition / 100f * byte.MaxValue);
                        report->reportCommon.TriggerR2[2] = (byte)(_config.TriggerR2ForceOrEndPosition / 100f * byte.MaxValue);
                        break;
                    case AdaptiveTriggerEffectType.Vibrate:
                        break;
                    case AdaptiveTriggerEffectType.Calibrate:
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            } else
            {
                report->reportCommon.TriggerL2[0] = (byte)AdaptiveTriggerEffectType.Default;
                report->reportCommon.TriggerR2[0] = (byte)AdaptiveTriggerEffectType.Default;
            }

            _writeFileHidDOutputReport(handle, report, OutputReportUSB.Size);
        }
    }

    private unsafe void UpdateTriggerState(
        GamepadInputData*                 input
      , SimulatedTriggerState         state
      , Action<SimulatedTriggerState> updateState
      , TriggerState                  triggerState
      , GamepadButtonsFlags           buttonMask
    )
    {
        switch (state)
        {
            case SimulatedTriggerState.None when triggerState is TriggerState.None:
                // input->ButtonsRaw = (ushort)(input->ButtonsRaw & ~mask);
                break;
            // TODO: This is basically never hit, because we always go from Light -> Full and hit single tap
            //  Would need to cache and check if full, before emitting light, but meh.
            // TODO: I think I would need to delay for X frames, to proper output a Full without a Light
            case SimulatedTriggerState.None when triggerState is TriggerState.Full:
                //input->ButtonsRaw = (ushort)(input->ButtonsRaw | mask);
                PluginLog.Info("None (Full) -> MimickDoubleTab");
                MimicDoubleTab();
                break;
            case SimulatedTriggerState.None when triggerState is TriggerState.Light:
                // PluginLog.Log("None (Light) -> SingleTap");
                updateState(SimulatedTriggerState.SingleTap);
                break;
            case SimulatedTriggerState.SingleTap when triggerState is TriggerState.None:
                // PluginLog.Log("SingleTap (None) -> None");
                updateState(SimulatedTriggerState.None);
                break;
            case SimulatedTriggerState.SingleTap when triggerState is TriggerState.Full:
                updateState(SimulatedTriggerState.DoubleTapNone);
                // PluginLog.Log("SingleTap (Full) -> DoubleTapNone -> MimickDoubleTab");
                _framework.RunOnTick(MimicDoubleTab, TimeSpan.FromMilliseconds(42));
                break;
            case SimulatedTriggerState.DoubleTapFirstTab:
                // PluginLog.Log("DoubleTabFirstTab");
                input->Buttons |= buttonMask;
                break;
            case SimulatedTriggerState.DoubleTapNone:
                // PluginLog.Log("DoubleTabNone");
                input->Buttons &= ~buttonMask;
                break;
            case SimulatedTriggerState.DoubleTabHold when triggerState is TriggerState.Full or TriggerState.Light:
                // PluginLog.Log("DoubleTabHold (Full/Light)");
                break;
            case SimulatedTriggerState.DoubleTabHold when triggerState is TriggerState.None:
                // PluginLog.Log("DoubleTabHold (None) -> None");
                updateState(SimulatedTriggerState.None);
                break;
            default:
                break;
        }

        return;

        void MimicDoubleTab()
        {
            // PluginLog.Log("??? -> DoubleTapFirstTab");
            updateState(SimulatedTriggerState.DoubleTapFirstTab);
            _framework.RunOnTick(() =>
            {
                // PluginLog.Log("DoubleTabFirstTab -> DoubleTapNone");
                updateState(SimulatedTriggerState.DoubleTapNone);
                _framework.RunOnTick(() =>
                {
                    // PluginLog.Log("DoubleTapNone -> DoubleTabHold");
                    updateState(SimulatedTriggerState.DoubleTabHold);
                }, TimeSpan.FromMilliseconds(35));
            }, TimeSpan.FromMilliseconds(35));
        }
    }

    #region Detour

    private unsafe void UpdatePadDeviceDetour(PadDevice* padDevice, float deltaTime)
    {
        _updatePadDeviceHook!.Original(padDevice, deltaTime);
        if (!_config.DualSenseTriggerCrossHotBarActivation || !GetDualSenseHandle().HasValue) return;

        var input = &padDevice->GamepadInputData;
        UpdateTriggerState(input,
            _l2SimulatedTriggerState,
            state => _l2SimulatedTriggerState = state,
            _l2TriggerState,
            GamepadButtonsFlags.L2);
        UpdateTriggerState(input,
            _r2SimulatedTriggerState,
            state => _r2SimulatedTriggerState = state,
            _r2TriggerState,
            GamepadButtonsFlags.R2);
    }

    private unsafe void ParseDualSenseRawInputReportDetour(byte* device, byte* rawReport, int reportLength, byte reportOffset, nint parsedReport)
    {
        _dualSenseReportHook!.Original(device, rawReport, reportLength, reportOffset, parsedReport);
        if (reportOffset != 0 || reportLength != InputReport.SizeUsb || rawReport[0] != InputReport.IdUsb) return;

        var report = (InputReport*)rawReport;
        _dualSenseExtraButtons = ExtraButtons((report->Buttons1 & (byte)Buttons1.Create) != 0, report->Buttons2);
        _l2TriggerState = ReadTriggerState(report->Buttons1, Buttons1.L2, report->L2);
        _r2TriggerState = ReadTriggerState(report->Buttons1, Buttons1.R2, report->R2);

        // The HID worker passes this handle from the device record to the game's report dispatcher.
        Volatile.Write(ref _dualSenseHandle, *(int*)(device + 0x08));
        Volatile.Write(ref _lastDualSenseReport, Environment.TickCount64);
    }

    private static TriggerState ReadTriggerState(byte buttons, Buttons1 trigger, byte force)
        => ((buttons & (byte)trigger) != 0, force) switch
        {
            (true, > 192)          => TriggerState.Full
          , (true, < 192 and > 42) => TriggerState.Light
          , _                      => TriggerState.None
        };

    private unsafe void ParseDualShock4RawInputReportDetour(byte* device, byte* rawReport, int reportLength, byte reportOffset, nint parsedReport)
    {
        _dualShock4ReportHook!.Original(device, rawReport, reportLength, reportOffset, parsedReport);
        if (reportOffset != 0 || reportLength != Interop.DualShock4.InputReport.Size ||
            rawReport[0] != Interop.DualShock4.InputReport.IdUsb) return;

        var report = (Interop.DualShock4.InputReport*)rawReport;
        _dualShock4ExtraButtons = ExtraButtons((report->Buttons2 & (byte)Buttons2.Touchpad) != 0, report->Buttons2);
        Volatile.Write(ref _lastDualShock4Report, Environment.TickCount64);
    }

    private static int ExtraButtons(bool macroPressed, byte buttons2)
        => (macroPressed ? 1 : 0) | ((buttons2 & (byte)Buttons2.PsHome) != 0 ? 2 : 0);

    private unsafe void PsExtraButtons(bool createPressed, bool psHomePressed)
    {
        if (!createPressed && !psHomePressed)
        {
            _createPressedLastReport = false;
            _psHomePressedLastReport = false;
            return;
        }

        var macroModule = RaptureMacroModule.Instance();
        var shellModule = RaptureShellModule.Instance();
        if (macroModule == null || shellModule == null) return;
        if (createPressed && !_createPressedLastReport)
        {
            var macro = macroModule->GetMacro(0, 96);
            if (macro != null && !shellModule->MacroLocked)
            {
                shellModule->ExecuteMacro(macro);
            }
        }

        _createPressedLastReport = createPressed;
        if (psHomePressed && !_psHomePressedLastReport)
        {
            if (_config.PsButtonDrawWeapon)
            {
                var uiState = UIState.Instance();
                var map = AgentMap.Instance();
                if (uiState == null) return;
                var isWeaponDrawn = uiState->WeaponState.IsUnsheathed;
                if (!shellModule->MacroLocked && map != null && !map->IsPlayerMoving)
                {
                    RaptureMacroModule.Macro drawWeaponMacro = default;
                    drawWeaponMacro.Name.Ctor();
                    foreach (ref var line in drawWeaponMacro.Lines) line.Ctor();
                    try
                    {
                        fixed (byte* cStr = isWeaponDrawn ? SheatheBytes : DrawBytes)
                        {
                            drawWeaponMacro.Lines[0].SetString(cStr);
                            shellModule->ExecuteMacro(&drawWeaponMacro);
                        }
                    }
                    finally
                    {
                        foreach (ref var line in drawWeaponMacro.Lines) line.Dtor();
                        drawWeaponMacro.Name.Dtor();
                    }

                } else
                {
                    uiState->WeaponState.SetUnsheathed2(!isWeaponDrawn);
                }
            } else
            {
                var macro = macroModule->GetMacro(0, 97);
                if (macro != null && !shellModule->MacroLocked)
                {
                    shellModule->ExecuteMacro(macro);
                }
            }
        }

        _psHomePressedLastReport = psHomePressed;
    }

    #endregion

    #region UI

    private void DrawUi()
    {
        // TODO (Chiv) Refactor to add/remove UI Event instead of boolean
#if DEBUG
            DrawDebugUi();
#endif
        if (!_shouldDrawConfigUi) return;
        (_shouldDrawConfigUi, var changed) = Config.DrawConfigUi(_config, _pluginInterface, _jobs, _allActions, ref _currentEnumerator);
        if (!changed) return;
#if DEBUG
                PluginLog.Verbose("Config changed, saving...");
#endif
        _pluginInterface.SavePluginConfig(_config);
        UpdateDualSenseState();
    }

    private void OnOpenConfigUi()
    {
        _shouldDrawConfigUi = true;
    }

    #endregion

    #region Dispose

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_isDisposed) return;
        if (disposing)
        {
            // TODO (Chiv) Still not quite sure about correct dispose
            // NOTE (Chiv) Explicit, non GC? call - remove managed thingies too.
            OnLogout();
            _pluginInterface.UiBuilder.OpenMainUi -= OnOpenConfigUi;
            _pluginInterface.UiBuilder.OpenConfigUi -= OnOpenConfigUi;
            _clientState.Login  -= OnLogin;
            _clientState.Logout -= OnClientLogout;
            _framework.Update -= CheckForGamepads;
            _commands.RemoveHandler(Command);
        }

        // NOTE (Chiv) Implicit, GC? call and explicit, non GC? call - remove unmanaged thingies.
        // Throws NPE if constructor/injection fails, so we safe-call here anyway.
        _updatePadDeviceHook?.Dispose();
        _dualSenseReportHook?.Dispose();
        _dualShock4ReportHook?.Dispose();
        _isDisposed = true;
    }

    ~GentleTouch()
    {
        Dispose(false);
    }

    #endregion
}
