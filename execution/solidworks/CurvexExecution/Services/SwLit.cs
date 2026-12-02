// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// SwLit: every SolidWorks enum value that the Curvex surface layer passes to the API, as an
// inline literal (the original project inlines swconst values the same way, e.g. "1 /* swDontRebuildActiveDoc */").
//
// WHY A TABLE: the sandbox that produced this code had no SolidWorks install and no swconst.dll, so
// these values come from the documented enum definitions, not from reflection. Each line carries the
// swconst enum + member it stands for in a machine-readable trailing comment:   // enum=<type> member=<name>
// tools/check-swconst.ps1 (run by build.ps1 and verify-installation.ps1) loads the REAL
// SolidWorks.Interop.swconst.dll from the user's install and compares every value. A mismatch fails the
// build; a missing enum/member is reported as UNVERIFIED. Do not add a literal without its trailing tag.
namespace CurvexExecution.Services
{
    internal static class SwLit
    {
        // --- body types ---
        public const int SolidBody = 0;            // enum=swBodyType_e member=swSolidBody
        public const int SheetBody = 1;            // enum=swBodyType_e member=swSheetBody
        public const int WireBody = 2;             // enum=swBodyType_e member=swWireBody

        // --- end / start conditions ---
        public const int EndCondBlind = 0;         // enum=swEndConditions_e member=swEndCondBlind
        public const int EndCondThroughAll = 1;    // enum=swEndConditions_e member=swEndCondThroughAll
        public const int EndCondUpToVertex = 3;    // enum=swEndConditions_e member=swEndCondUpToVertex
        public const int EndCondUpToSurface = 4;   // enum=swEndConditions_e member=swEndCondUpToSurface
        public const int EndCondMidPlane = 6;      // enum=swEndConditions_e member=swEndCondMidPlane
        public const int StartSketchPlane = 0;     // enum=swStartConditions_e member=swStartSketchPlane

        // --- revolve ---
        public const int RevolveOneDirection = 0;  // enum=swRevolveType_e member=swRevolveTypeOneDirection
        public const int RevolveMidPlane = 1;      // enum=swRevolveType_e member=swRevolveTypeMidPlane
        public const int RevolveTwoDirection = 2;  // enum=swRevolveType_e member=swRevolveTypeTwoDirection

        // --- extend surface ---
        public const int ExtendDistance = 0;       // enum=swSurfaceExtendEndCond_e member=swSurfaceExtendEndCondDistance
        public const int ExtendUpToPoint = 1;      // enum=swSurfaceExtendEndCond_e member=swSurfaceExtendEndCondUpToPoint
        public const int ExtendUpToSurface = 2;    // enum=swSurfaceExtendEndCond_e member=swSurfaceExtendEndCondUpToSurface

        // --- delete face ---
        public const int DeleteFaceDelete = 0;     // enum=swFaceDeleteOption_e member=swFaceDelete_Default
        public const int DeleteFacePatch = 1;      // enum=swFaceDeleteOption_e member=swFaceDelete_Patch
        public const int DeleteFaceFill = 2;       // enum=swFaceDeleteOption_e member=swFaceDelete_Fill

        // --- move face ---
        public const int MoveFaceOffset = 0;       // enum=swMoveFaceType_e member=swMoveFaceTypeOffset
        public const int MoveFaceTranslate = 1;    // enum=swMoveFaceType_e member=swMoveFaceTypeTranslate
        public const int MoveFaceRotate = 2;       // enum=swMoveFaceType_e member=swMoveFaceTypeRotate

        // --- ruled surface ---
        public const int RuledTangent = 1;         // enum=swRuledSurfaceType_e member=swRuledSurfaceType_TangentToSurface
        public const int RuledNormal = 2;          // enum=swRuledSurfaceType_e member=swRuledSurfaceType_NormalToSurface
        public const int RuledTaperedToVector = 3; // enum=swRuledSurfaceType_e member=swRuledSurfaceType_TaperedToVector
        public const int RuledPerpToVector = 4;    // enum=swRuledSurfaceType_e member=swRuledSurfaceType_PerpendicularToVector
        public const int RuledSweep = 5;           // enum=swRuledSurfaceType_e member=swRuledSurfaceType_Sweep

        // --- thicken ---
        public const int ThickenSide1 = 0;         // enum=swThickenThicknessType_e member=swThickenSideOne
        public const int ThickenSide2 = 1;         // enum=swThickenThicknessType_e member=swThickenSideTwo
        public const int ThickenBoth = 2;          // enum=swThickenThicknessType_e member=swThickenSideBoth

        // --- fillet ---
        public const int FilletPropagate = 1;      // enum=swFeatureFilletOptions_e member=swFeatureFilletPropagate
        public const int FilletUniformRadius = 2;  // enum=swFeatureFilletOptions_e member=swFeatureFilletUniformRadius
        public const int FilletSimple = 0;         // enum=swFeatureFilletType_e member=swFeatureFilletType_Simple
        public const int FilletFace = 2;           // enum=swFeatureFilletType_e member=swFeatureFilletType_Face

        // --- helix ---
        public const int HelixPitchAndRevolution = 0;  // enum=swHelixDefinedBy_e member=swHelixDefinedByPitchAndRevolution
        public const int HelixHeightAndRevolution = 1; // enum=swHelixDefinedBy_e member=swHelixDefinedByHeightAndRevolution
        public const int HelixHeightAndPitch = 2;      // enum=swHelixDefinedBy_e member=swHelixDefinedByHeightAndPitch
        public const int HelixSpiral = 3;              // enum=swHelixDefinedBy_e member=swHelixDefinedBySpiral

        // --- sweep / loft tangency ---
        public const int TwistFollowPath = 0;      // enum=swTwistControlType_e member=swTwistControlFollowPath
        public const int TangencyNone = 0;         // enum=swTangencyType_e member=swTangencyNone

        // --- untrim ---
        public const int UntrimAllEdges = 0;       // enum=swFaceUntrimType_e member=swFaceUntrimTypeAllEdges
        public const int UntrimInternalEdges = 1;  // enum=swFaceUntrimType_e member=swFaceUntrimTypeInternalEdges
        public const int UntrimExternalEdges = 2;  // enum=swFaceUntrimType_e member=swFaceUntrimTypeExternalEdges
        public const int UntrimEdgeExtend = 2;     // enum=swEdgeUntrimType_e member=swEdgeUntrimTypeExtendEdges
        public const int UntrimEdgeConnect = 1;    // enum=swEdgeUntrimType_e member=swEdgeUntrimTypeConnectEndPoints

        // --- verified against the installed swconst dump (SW 2026 SP4.1, 14.11.2026) unless enum=? ---
        public const int NetBlendTypeBoundarySurface = 2; // enum=? member=? (InsertNetBlend2 Type for a boundary SURFACE; Stage-1 API research)
        public const int FillContact = 0;          // enum=swContactType_e member=swContact
        public const int FillTangent = 1;          // enum=swContactType_e member=swTangent
        public const int FillCurvature = 2;        // enum=swContactType_e member=swCurvature

        // --- rebuild / document ---
        public const int DontRebuildActiveDoc = 1; // enum=swRebuildOnActivation_e member=swDontRebuildActiveDoc
    }
}

namespace CurvexExecution.Services
{
    internal static class SwLitRef
    {
        public const int Perpendicular = 2;        // enum=swRefPlaneReferenceConstraints_e member=swRefPlaneReferenceConstraint_Perpendicular
        public const int Coincident = 4;           // enum=swRefPlaneReferenceConstraints_e member=swRefPlaneReferenceConstraint_Coincident
    }
}
