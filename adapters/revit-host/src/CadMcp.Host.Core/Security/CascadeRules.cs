namespace CadMcp.Host.Core;

/// <summary>
/// Cascade check after a host transaction (OpContext.Tx): what a change of an element the operation did not target means.
/// The host never deletes an element that existed before the operation (it deletes only its own candidate created in the
/// same transaction), so every such deletion is a Revit cascade — the regeneration of something the operation changed.
///
/// POST-STAB-FIX-01 (REAUD-007): before the fix only model-category elements were protected; the engineer's drawing work —
/// tags, dimensions, text, multi-rebar annotations, grids, levels, views, viewports — could disappear in a cascade (a tag of
/// a bar that a quantity change removes, a dimension to that bar) and the operation still committed. Now a pre-existing
/// drawing element that the host does not own is protected like a model element: its deletion, and the loss of segments
/// of a dimension (Revit drops references that no longer exist), roll the whole operation back with CASCADE_BLOCKED —
/// unless the operator's task area lists the element (by id or category). Passive regeneration (a dimension value, a tag
/// text or a leader that follows the changed element) is not a violation. Authorization is never inferred from the
/// annotated element: a task area of host ids admits the hosted rebar, not the engineer's tag of it.
/// </summary>
public static class CascadeRules
{
    public const string DeletedManuallyEditedOwned = "deleted_manually_edited_owned";
    public const string DeletedNonOwnedModel = "deleted_non_owned_model";
    public const string DeletedNonOwnedAnnotation = "deleted_non_owned_annotation";
    public const string NonOwnedAnnotationLostReferences = "non_owned_annotation_lost_references";

    /// <summary>The violation for a deleted element, or null when the deletion is allowed.</summary>
    /// <param name="inTaskArea">listed in the task area of the operator's scope (explicit authorization)</param>
    /// <param name="staleBefore">a host-stamped element the engineer had edited (or a copied / legacy stamp)</param>
    /// <param name="ownedBefore">carried a host stamp before the operation</param>
    /// <param name="modelBefore">a model-category element before the operation</param>
    /// <param name="drawingBefore">one of the engineer's drawing elements before the operation (REAUD-007)</param>
    /// <param name="annotationGuard">false only for a test-build request that reproduces the behaviour before the fix</param>
    public static string? Deleted(bool inTaskArea, bool staleBefore, bool ownedBefore, bool modelBefore, bool drawingBefore,
                                  bool annotationGuard = true)
    {
        if (inTaskArea) return null;
        if (staleBefore) return DeletedManuallyEditedOwned;
        if (ownedBefore) return null;
        if (modelBefore) return DeletedNonOwnedModel;
        if (drawingBefore && annotationGuard) return DeletedNonOwnedAnnotation;
        return null;
    }

    /// <summary>Segments of a dimension as compared here: a single-segment dimension counts as one (Revit reports 0).</summary>
    public static int Segments(int numberOfSegments) => Math.Max(1, numberOfSegments);

    /// <summary>True when a surviving dimension of the engineer has fewer segments than before (a reference was dropped).
    /// <paramref name="before"/> 0 = not a dimension (nothing compared).</summary>
    public static bool LostReferences(int before, int after) => before > 0 && after < before;
}
