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

    private int selected;
    private float bend;
    private Vector3 centimetres;
    private LivePosePoint? point;
    private LivePosePoint origin;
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
            contact.CancelPick();
            point = null;
            Notice.Draw(Severity.Info, problem);
            return;
        }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##pose-limb", Limbs[selected].Label))
        {
            for (var i = 0; i < Limbs.Length; i++)
                if (ImGui.Selectable(Limbs[i].Label, i == selected) && i != selected)
                {
                    Leave();
                    (selected, feedback, bend, centimetres) = (i, null, 0, Vector3.Zero);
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
        using (Ui.Disabled(!editor.CanUndo))
            if (ImGui.Button("Undo pose edit"))
                feedback = editor.Undo();
        if (ImGui.CollapsingHeader("Fine adjustment"))
        {
            ImGui.SliderFloat("Bend", ref bend, -180, 180, "%.0f deg");
            Ui.Tooltip("Turn the elbow or knee around the reach on the next move.");
            ImGui.InputFloat3("Move (cm)", ref centimetres);
            Ui.Tooltip("X moves left, Y up, Z forward in your character's axes.");
            using (Ui.Disabled(point == null || centimetres == Vector3.Zero && bend == 0))
                if (ImGui.Button("Apply movement") && Begin())
                {
                    Apply(centimetres / 100);
                    Finish();
                    centimetres = Vector3.Zero;
                }
        }
        if (point == null)
            Notice.Draw(Severity.Info, "Waiting for the selected limb on your character's drawn skeleton.");
        else if (feedback != null)
            Notice.Draw(Severity.Warning, feedback);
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
        if (problem != null || contact.Picking || contact.HeldOn(Limbs[selected].Bone) != null || point is not { } current)
            return null;
        if (gesture != null && current.Identity != origin.Identity)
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
        var limb = skeleton.Capture(Limbs[selected].Bone, current.Identity);
        if (limb == null)
        {
            feedback = "This skeleton has no usable IK chain for that limb.";
            return false;
        }
        feedback = editor.Begin();
        if (feedback != null)
            return false;
        (origin, gesture) = (current, limb);
        return true;
    }

    protected override void Move(Matrix4x4 matrix)
    {
        if (!Apply(Vector3.TransformNormal(matrix.Translation - origin.Position, inverseRoot)))
            End();
    }

    private bool Apply(Vector3 displacement)
    {
        if (gesture?.Solve(displacement, bend) is not { } turns)
        {
            feedback = "APE could not solve this movement.";
            return false;
        }
        feedback = editor.Apply(turns);
        return feedback == null;
    }

    protected override void Finish()
    {
        if (gesture == null)
            return;
        gesture = null;
        bend = 0;
        if (editor.End() is { } failure)
            feedback = failure;
    }
}
