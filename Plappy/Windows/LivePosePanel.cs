using System.Numerics;
using Ape.Posing;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using LinkUi;
using Plappy.Game;
using Plappy.Sync;
using Plappy.Windows.Fancy;

namespace Plappy.Windows;

internal sealed class LivePosePanel(HeelsPoseEditor editor, LivePoseSkeleton skeleton, LivePoseContact contact, Func<bool> inGPose)
    : WorldGizmo(0x504D, "##plappy-pose-gizmo", ImGuizmoOperation.Translate)
{
    private static readonly (string Label, string Bone)[] Limbs =
        [("Left hand", PinChains.HandL), ("Right hand", PinChains.HandR), ("Left foot", PinChains.FootL), ("Right foot", PinChains.FootR)];

    private bool reach;
    private int selected;
    private LivePoseBone? bone;
    private string search = "";
    private float bend;
    private Vector3 centimetres, degrees, scaleDelta;
    private LivePosePoint? point;
    private LivePosePoint? origin;
    private Matrix4x4 inverseRoot;
    private LivePoseLimb? gesture;
    private string? problem, feedback;
    private ContactActor? partner;
    private double lastScroll = double.NegativeInfinity;

    public void Controls()
    {
        problem = inGPose() ? "Leave GPose to adjust your live character." : editor.Problem;
        if (problem != null)
        {
            Leave();
            point = null;
            Notice.Draw(Severity.Info, problem);
            return;
        }
        if (ImGui.RadioButton("Bones", !reach) && reach)
            SwitchMode(false);
        ImGui.SameLine();
        if (ImGui.RadioButton("Reach (IK)", reach) && !reach)
            SwitchMode(true);
        Ui.Tooltip("Move a hand or foot with the whole limb, or place a hand on a body.");
        if (reach)
            DrawReach();
        else
            DrawBones();
        using (Ui.Disabled(!editor.CanUndo))
            if (ImGui.Button("Undo pose edit"))
                feedback = editor.Undo();
        if (feedback != null)
            Notice.Draw(Severity.Warning, feedback);
    }

    private void SwitchMode(bool useReach)
    {
        ResetSelection();
        reach = useReach;
    }

    private void ResetSelection()
    {
        Leave();
        feedback = null;
        bend = 0;
        centimetres = degrees = scaleDelta = Vector3.Zero;
    }

    private static string Describe(LivePoseBone item)
    {
        var part = item.Partial switch
        {
            0 => "Body",
            1 => "Face",
            2 => "Hair",
            3 => "Headgear",
            4 => "Gear",
            _ => $"Part {item.Partial}",
        };
        return item.Label == item.Name ? $"{part} / {item.Name}" : $"{part} / {item.Label} ({item.Name})";
    }

    private void DrawBones()
    {
        var bones = editor.Bones;
        point = null;
        if (bone is { } previous && !bones.Contains(previous))
        {
            ResetSelection();
            bone = null;
        }
        if (bones.Count == 0)
        {
            Ui.HintWrapped("Waiting for your character's bones.");
            return;
        }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##pose-bone", bone is { } picked ? Describe(picked) : "Choose a bone", ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.IsWindowAppearing())
            {
                search = "";
                ImGui.SetKeyboardFocusHere();
            }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##find-bone", "Search by name or body part", ref search, 100);
            if (ImGui.BeginChild("##pose-bones", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 10)))
            {
                var found = false;
                foreach (var item in bones)
                {
                    var label = Describe(item);
                    if (!label.Contains(search, StringComparison.OrdinalIgnoreCase))
                        continue;
                    found = true;
                    if (ImGui.Selectable(label, item == bone))
                    {
                        ResetSelection();
                        bone = item;
                        ImGui.CloseCurrentPopup();
                    }
                    Ui.Tooltip(label);
                }
                if (!found)
                    Ui.HintWrapped("No matching bones.");
            }
            ImGui.EndChild();
            ImGui.EndCombo();
        }
        if (bone is not { } target)
            return;
        if (target.Partial == 0 && contact.HeldOn(target.Name) != null)
        {
            DrawContact(target.Name);
            return;
        }
        point = skeleton.Read(target.Name, target.Partial);
        if (point == null)
        {
            Ui.HintWrapped("Waiting for this bone on your character's drawn skeleton.");
            return;
        }
        Ui.HintWrapped("Drag the arrows or enter X, Y and Z offsets.");
        ImGui.InputFloat3("Move (cm)", ref centimetres);
        Ui.Tooltip("X moves left, Y up, Z forward in your character's axes.");
        ImGui.InputFloat3("Rotate (deg)", ref degrees);
        Ui.Tooltip("Rotate around the bone's local X, Y and Z axes.");
        ImGui.InputFloat3("Scale delta", ref scaleDelta);
        Ui.Tooltip("Add to each axis. Zero keeps its size. Enter 0.1 to add 10 percentage points.");
        using (Ui.Disabled(centimetres == Vector3.Zero && degrees == Vector3.Zero && scaleDelta == Vector3.Zero))
            if (ImGui.Button("Apply offsets") && Begin())
            {
                feedback = editor.Apply(centimetres / 100, degrees, scaleDelta);
                Finish();
                if (feedback == null)
                    centimetres = degrees = scaleDelta = Vector3.Zero;
            }
        ImGui.SameLine();
    }

    private void DrawReach()
    {
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##pose-limb", Limbs[selected].Label))
        {
            for (var i = 0; i < Limbs.Length; i++)
                if (ImGui.Selectable(Limbs[i].Label, i == selected) && i != selected)
                {
                    ResetSelection();
                    selected = i;
                }
            ImGui.EndCombo();
        }
        point = skeleton.Read(Limbs[selected].Bone);
        var hand = Limbs[selected].Bone;
        if (hand is PinChains.HandL or PinChains.HandR)
        {
            DrawContact(hand);
            if (contact.Picking || contact.HeldOn(hand) != null)
                return;
            ImGui.Separator();
        }
        Ui.HintWrapped("Drag the arrows on your character to move the selected limb.");
        if (ImGui.CollapsingHeader("Fine adjustment"))
        {
            ImGui.SliderFloat("Bend", ref bend, -180, 180, "%.0f deg");
            Ui.Tooltip("Turn the elbow or knee around the reach on the next move.");
            ImGui.InputFloat3("Move (cm)", ref centimetres);
            Ui.Tooltip("X moves left, Y up, Z forward in your character's axes.");
            using (Ui.Disabled(point == null || centimetres == Vector3.Zero && bend == 0))
                if (ImGui.Button("Apply movement") && Begin())
                {
                    ApplyReach(centimetres / 100);
                    Finish();
                    centimetres = Vector3.Zero;
                }
        }
        if (point == null)
            Notice.Draw(Severity.Info, "Waiting for the selected limb on your character's drawn skeleton.");
    }

    private void DrawContact(string hand)
    {
        if (contact.Picking)
        {
            var name = contact.PickingName == "Your body" ? "your body" : contact.PickingName;
            Ui.HintWrapped(contact.Working ? "Fitting the palm and fingers to the surface." : contact.CanClick
                ? $"Click the spot on {name} where the palm should rest." : $"Reading the drawn surface of {name}.");
            if (ImGui.Button("Cancel placement"))
                contact.CancelPick();
        }
        else if (contact.HeldOn(hand) is { } heldOn)
        {
            Ui.HintWrapped(contact.OutOfReach(hand) ? $"{heldOn} is out of reach. The hand will follow again when it can." : $"Holding contact with {heldOn}.");
            if (contact.Sharing(hand) is { } sharing)
                Ui.HintWrapped(sharing);
            if (ImGui.Button("Release hand"))
                contact.Release(hand);
        }
        else
        {
            var self = contact.Self;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##contact-body", partner?.Name ?? "Your body"))
            {
                if (ImGui.Selectable("Your body", partner == null))
                    partner = null;
                foreach (var actor in contact.Partners())
                    if (ImGui.Selectable($"{actor.Name}##contact-{actor.Index}", partner == actor))
                        partner = actor;
                ImGui.EndCombo();
            }
            Ui.Tooltip("Choose yourself, a partner in Plappy, or the character you have targeted.");
            var target = partner ?? self;
            using (Ui.Disabled(point == null || target == null || !contact.Present(target)))
                if (ImGui.Button("Place hand on body") && target != null)
                {
                    End();
                    feedback = null;
                    contact.BeginPick(hand, target);
                }
        }
        if (contact.Notice(hand) is { } notice)
            Notice.Draw(Severity.Info, notice);
    }

    public void Overlay()
    {
        if (!contact.Picking)
        {
            Draw();
            return;
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            contact.CancelPick();
            return;
        }
        if (!contact.CanClick || ImGui.IsAnyItemActive() || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) ||
            ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        var viewport = ImGui.GetMainViewport();
        var mouse = ImGui.GetMousePos();
        if (!ImGui.IsMouseHoveringRect(viewport.Pos, viewport.Pos + viewport.Size, false))
            return;
        if (ImGui.GetIO().MouseWheel != 0)
            lastScroll = ImGui.GetTime();
        if (ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsMouseDown(ImGuiMouseButton.Middle) ||
            ImGui.GetTime() - lastScroll < .2)
            return;
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        ImGui.SetNextFrameWantCaptureMouse(true);
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && GameCamera.Ray(mouse, viewport.Pos, viewport.Size) is { } ray)
            contact.Click(ray.Origin, ray.Direction);
    }

    public void Leave()
    {
        End();
        contact.CancelPick();
    }

    protected override Matrix4x4? Target()
    {
        if (problem != null || contact.Picking || reach && contact.HeldOn(Limbs[selected].Bone) != null || point is not { } current)
            return null;
        if (origin is { } start && current.Identity != start.Identity)
        {
            feedback = "Your character was redrawn. Start a new drag.";
            return null;
        }
        return Matrix4x4.CreateTranslation(current.Position);
    }

    protected override bool Begin()
    {
        if (point is not { } current || !Matrix4x4.Invert(current.World, out inverseRoot))
            return false;
        if (reach)
        {
            gesture = skeleton.Capture(Limbs[selected].Bone, current.Identity);
            if (gesture == null)
            {
                feedback = "This skeleton has no usable IK chain for that limb.";
                return false;
            }
            feedback = editor.Begin();
        }
        else if (bone is { } target)
            feedback = editor.Begin(target, current);
        else
            return false;
        if (feedback != null)
            return false;
        origin = current;
        return true;
    }

    protected override void Move(Matrix4x4 matrix)
    {
        if (origin is not { } start)
            return;
        var displacement = Vector3.TransformNormal(matrix.Translation - start.Position, inverseRoot);
        if (reach)
            ApplyReach(displacement);
        else
            feedback = editor.Apply(displacement, Vector3.Zero, Vector3.Zero);
        if (feedback != null)
            End();
    }

    private void ApplyReach(Vector3 displacement)
    {
        if (gesture?.Solve(displacement, bend) is not { } turns)
        {
            feedback = "APE could not solve this movement.";
            return;
        }
        feedback = editor.Apply(turns);
    }

    protected override void Finish()
    {
        if (origin == null)
            return;
        origin = null;
        gesture = null;
        bend = 0;
        if (editor.End() is { } failure)
            feedback = failure;
    }
}
