using System.Numerics;
using Ape.Posing;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using LinkUi;
using Plappy.Game;
using Plappy.Sync;
using Plappy.Windows.Fancy;

namespace Plappy.Windows;

internal sealed class LivePosePanel(HeelsPoseEditor editor, LivePoseSkeleton skeleton, Func<bool> inGPose)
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

    public void Controls()
    {
        problem = inGPose() ? "Leave GPose to adjust your live character." : editor.Problem;
        if (problem != null)
        {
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
                    End();
                    (selected, feedback, bend, centimetres) = (i, null, 0, Vector3.Zero);
                }
            ImGui.EndCombo();
        }
        point = skeleton.Read(Limbs[selected].Bone);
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

    protected override Matrix4x4? Target()
    {
        if (problem != null || point is not { } current)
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
