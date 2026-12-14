using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using GentleTouch.Triggers;
using Dalamud.Bindings.ImGui;

#if DEBUG
namespace GentleTouch
{
    public partial class GentleTouch
    {
        
        [PluginService]
        private static IGameGui _gameGui { get; set; } = null!;
        private unsafe void DrawDebugUi()
        {
            //ImGui.PushStyleColor(ImGuiCol.WindowBg, 0xFF000000);
            ImGui.SetNextWindowBgAlpha(1);
            if(!ImGui.Begin($"{PluginName} Debug")) { ImGui.End(); return;}


            var devices = InputDeviceManager.Instance();
            if (devices != null && devices->PadDevice != null)
            {
                ImGui.Text($"Pad buttons: {devices->PadDevice->GamepadInputData.Buttons}");
            }

            ImGui.Separator();
            ImGui.PushItemWidth(100);
            ImGui.InputInt("RightMotorSpeed", ref _rightMotorSpeed);
            ImGui.SameLine();
            ImGui.InputInt("LeftMotorSpeed", ref _leftMotorSpeed);
            ImGui.InputInt("Cooldown Group", ref _cooldownGroup);
            if (ImGui.Button("Test Vibration"))
            {
                SetControllerState(Math.Clamp(_leftMotorSpeed, 0, 100), Math.Clamp(_rightMotorSpeed, 0, 100));
            }

            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(1, 0, 0, 1));
            ImGui.SameLine();
            if (ImGui.Button("Stop Vibration")) SetControllerState(0, 0);

            ImGui.PopStyleColor();
            ImGui.PopItemWidth();
            ImGui.Separator();
            
            ImGui.Text("Current Conditions:");
            //ImGui.Separator();
            var didAny = false;

            for (var i = 0; i < _condition.MaxEntries; i++)
            {
                var typedCondition = (ConditionFlag) i;
                var cond = _condition[typedCondition];

                if (!cond) {
                    continue;
                }

                didAny = true;

                ImGui.Text($"ID: {i} Enum: {typedCondition}");
            }

            if (!didAny) {
                ImGui.Text("None. Talk to a shop NPC or visit a market board to find out more!!!!!!!");
            }
            
            ImGui.Separator();            
            if (_highestPriorityTrigger is CooldownTrigger ct)
            {
                ImGui.Text("Current active Cooldown Trigger");
                ImGui.Text(
                    $"Priority:       {ct.Priority}" +
                    $"\nAction Name:  {ct.ActionName}" +
                    $"\nAction Id:      {ct.ActionId:00}" +
                    $"\nJob Id:         {ct.JobId:00}" +
                    $"\nPattern Name: {ct.Pattern.Name}");
                ImGui.Separator();
            }

            var actionManager = ActionManager.Instance();
            if (actionManager != null && actionManager->GetRecastGroupDetail(_cooldownGroup - 1) is var cooldown && cooldown != null)
            {
                ImGui.Text($"Cooldown Elapsed: {cooldown->Elapsed}");
                ImGui.Text($"Cooldown Total: {cooldown->Total}");
                ImGui.Text($"IsCooldown: {cooldown->IsActive}");
                ImGui.Text($"ActionID: {cooldown->ActionId}");
            }

            ImGui.Separator();

            if (_objects.LocalPlayer is not { } localPlayer) return;
            ImGui.Text($"CurrentEnumerator: {_currentEnumerator}");
            
            for(var i = 0; i < _objects.Length; i ++)
            {
                var gameObject = _objects[i];
                if  (gameObject is null) continue;
                if (gameObject.ObjectKind != ObjectKind.EventObj) continue;
                var direction = localPlayer.Position.Z - gameObject.Position.Z > 3
                    ? "DOWN"
                    : "UP";
                var actualDistance = Vector3.Distance(localPlayer.Position, gameObject.Position);

                var gameObjectName = gameObject.Name.TextValue;
                ImGui.Text($"{gameObject.GameObjectId}:{gameObjectName}" +
                           $" ({gameObject.Position.X},{gameObject.Position.Y},{gameObject.Position.Z})" +
                           $" ({gameObject.Rotation})" +
                           $" {direction}" +
                           $" Targetable {gameObject.IsTargetable}" +
                           $" Dis {actualDistance}");

                if(!_config.SenseAetherCurrents) continue;
                if (!_gameGui.WorldToScreen(gameObject.Position, out var screenCoords)) continue;
                
                if (actualDistance * actualDistance > _config.MaxAetherCurrentSenseDistanceSquared)
                    continue;
                ImGui.PushID(i);
                ImGui.SetNextWindowPos(new Vector2(screenCoords.X, screenCoords.Y));
                ImGui.SetNextWindowBgAlpha(
                    (float)Math.Max(1 - (actualDistance / _config.MaxAetherCurrentSenseDistanceSquared), 0.2));
                if (ImGui.Begin("Actor" + i,
                    ImGuiWindowFlags.NoDecoration |
                    ImGuiWindowFlags.AlwaysAutoResize |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoMouseInputs |
                    ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav)) {
                    ImGui.Text(
                        $"{gameObject.Address.ToInt64():X}-{gameObject.GameObjectId:X}[{i}] - {gameObject.ObjectKind} - {gameObjectName} - {actualDistance} Targetable {gameObject.IsTargetable}");
                    ImGui.End();
                }
                ImGui.PopID();
            }

            ImGui.End();
        }

    }
}
#endif