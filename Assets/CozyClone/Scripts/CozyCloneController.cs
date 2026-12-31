using Cilbox;
using System.Collections.Generic;
using Basis.Scripts.BasisSdk;
using Basis.Scripts.BasisSdk.Players;
using Basis.Scripts.Drivers;
using Basis.Scripts.Networking;
using UnityEngine;

/// <summary>
/// Spawns a copy of the deploying player's avatar under this prop and keeps it in sync: bone pose
/// and face blendshapes every frame, outfit toggles and avatar size a few times a second. Everyone
/// in the instance sees the same copy, and it can be picked up and carried around.
///
/// Runs inside the Cilbox prop sandbox, where every call into Unity is expensive. The per-frame
/// work therefore belongs to the native transformSync and blendshapeSync shims (see BuildClone),
/// and everything this script does itself runs from Poll at a fixed, low rate.
///
/// There are no event subscriptions on purpose. A sandboxed handler can't be reliably removed with
/// -=, and polling also catches the avatar changes Basis raises no event for (the far-LOD swap).
/// </summary>
[Cilboxable]
public sealed class CozyCloneController : MonoBehaviour
{
    [Header("Wiring")]
    [Tooltip("Anchor the avatar copy hangs under. Its position offsets the copy from the prop origin (the copy's feet sit at the anchor); its rotation is deliberately ignored, see BuildClone.")]
    public Transform displayRoot;

    [Header("Experimental")]
    [Tooltip("Leave the avatar's jiggle physics running on the copy, so hands can push its hair, ears, tail and so on. Costs a second set of the avatar's jiggle simulation. Untick for a purely mirrored copy.")]
    public bool keepJiggles = true;

    // How Unity prints a jiggle component. The sandbox won't let a prop name the type itself.
    private const string JiggleRigSuffix = "(GatorDragonGames.JigglePhysics.JiggleRig)";

    // Seconds between polls. All of these are time based so behaviour doesn't change with frame rate.
    private const float PollInterval = 0.2f;
    private const float OwnerPollInterval = 1f;

    // How long to look for the deploying player before saying so in the log. The search carries on.
    private const float OwnerWarningDelay = 30f;

    private const float BlendshapeEpsilon = 0.01f;

    // Shortest hip/shoulder span worth reading a heading off, squared. Well under any real avatar's
    // (a hip span is tens of centimetres) and above the noise on a body folded side-on to the floor.
    private const float FacingEpsilonSqr = 1e-6f;

    // Grab box changes smaller than this (prop-local metres) aren't worth a physics update.
    private const float FitEpsilon = 0.01f;

    private float nextPoll;
    private float nextOwnerPoll;
    private float ownerWarningTime;
    private string creatorUuid;
    private IBasisPlayer clonedPlayer;

    private GameObject sourceRoot;
    private Transform sourceTransform;
    private GameObject cloneRoot;
    private Transform cloneTransform;
    private Vector3 appliedScale;

    private Basis.Shims.BasisTransformSyncShim transformSync;
    private Basis.Shims.BasisBlendShapeSyncShim blendshapeSync;

    // Skinned meshes first, then rigid ones: index >= skinnedCount means a rigid accessory.
    private Renderer[] sourceRenderers;
    private Renderer[] cloneRenderers;
    private int[] rendererVisible;
    private int rendererCount;
    private int skinnedCount;

    private Transform[] silhouetteBones;
    private float[] silhouettePositions;
    private int silhouetteCount;

    private BoxCollider grabCollider;
    private Transform highlight;
    private bool fitAny;
    private float minX;
    private float minY;
    private float minZ;
    private float maxX;
    private float maxY;
    private float maxZ;
    private float fitMinX;
    private float fitMinY;
    private float fitMinZ;
    private float fitMaxX;
    private float fitMaxY;
    private float fitMaxZ;

    private void Start()
    {
        grabCollider = GetComponent<BoxCollider>();
        ownerWarningTime = Time.unscaledTime + OwnerWarningDelay;

        // Don't build here. Basis's pickup makes its hover highlight in its own Start, and only from
        // the grab box if it finds no meshes under the prop yet. The first Update comes after that.
    }

    /// <summary>
    /// Don't add continuous copying here. Pose belongs in transformSync and face shapes in
    /// blendshapeSync, both of which run natively.
    /// </summary>
    private void Update()
    {
        if (Time.unscaledTime < nextPoll)
        {
            return;
        }
        Poll();
    }

    private void Poll()
    {
        float now = Time.unscaledTime;
        nextPoll = now + PollInterval;

        if (now >= nextOwnerPoll)
        {
            nextOwnerPoll = now + OwnerPollInterval;
            ResolvePlayer(now);
        }
        if (clonedPlayer == null)
        {
            return;
        }

        // A different animator object means the player changed avatar and every transform cached
        // here is dead. None at all means a swap is in progress: keep the old copy until it's done.
        BasisAvatar avatar = clonedPlayer.BasisAvatar;
        if (avatar == null || avatar.Animator == null)
        {
            return;
        }
        if (avatar.Animator.gameObject != sourceRoot)
        {
            GenerateClone();
            return;
        }
        if (cloneRoot == null)
        {
            return;
        }

        SyncScale();
        SyncVisibility();
        FitGrabCollider();
    }

    /// <summary>
    /// Work out who to clone: whoever deployed the prop. Keeps running for the life of the prop, so
    /// the copy goes away when they leave and comes back when they rejoin.
    ///
    /// Not driven off network ownership, which changes hands when somebody grabs the prop. The
    /// creator UUID is the same answer on every client.
    /// </summary>
    private void ResolvePlayer(float now)
    {
        IBasisPlayer found = null;
        if (!BasisNetworkConnection.LocalPlayerIsConnected)
        {
            found = BasisLocalPlayer.Instance;
        }
        else
        {
            if (string.IsNullOrEmpty(creatorUuid))
            {
                creatorUuid = BasisContent.CreatorUUID(this);
            }
            BasisNetworkPlayers.TryGetPlayerByUUID(creatorUuid, out found);
        }

        if (found == null && ownerWarningTime > 0f && now >= ownerWarningTime)
        {
            ownerWarningTime = 0f;
            Debug.LogWarning("[CozyClone] Nobody to clone yet: " + (string.IsNullOrEmpty(creatorUuid)
                ? "nothing on the prop says who deployed it."
                : "the player who deployed it isn't in this instance.") + " Still looking.");
        }

        if (found == clonedPlayer)
        {
            return;
        }
        DestroyClone();
        clonedPlayer = found;
    }

    /// <summary>
    /// Throw away the current copy and build a fresh one. Safe to call repeatedly.
    /// </summary>
    public void GenerateClone()
    {
        DestroyClone();
        BuildClone();
        if (cloneRoot != null)
        {
            FitGrabCollider();
        }
    }

    private void BuildClone()
    {
        if (clonedPlayer == null || clonedPlayer.BasisAvatar == null || clonedPlayer.BasisAvatar.Animator == null)
        {
            return;
        }

        Animator sourceAnimator = clonedPlayer.BasisAvatar.Animator;
        sourceRoot = sourceAnimator.gameObject;
        sourceTransform = sourceRoot.transform;

        // The sandbox routes Instantiate through the content sanitizer, so what comes back is
        // already parented under displayRoot with the non-whitelisted components stripped out.
        cloneRoot = Object.Instantiate(sourceRoot, displayRoot);
        if (cloneRoot == null)
        {
            Debug.LogError("[CozyClone] Instantiate returned null; cannot build the clone copy.");
            return;
        }
        cloneTransform = cloneRoot.transform;

        // Destroy is deferred to the end of the frame, so the clone's Animator can still be asked
        // for its humanoid bones below. The Transforms it hands back stay valid.
        StripCloneComponents();
        Animator cloneAnimator = cloneRoot.GetComponent<Animator>();

        cloneTransform.localPosition = Vector3.zero;
        appliedScale = sourceTransform.lossyScale;
        cloneTransform.localScale = appliedScale;

        // Stand the copy up facing the way the prop points. The prop root's rotation is the only
        // part of this the network carries (BasisPickupSyncNetworking syncs it), so every client
        // that agrees on the prop agrees on the copy, and BasisProp's FaceThePlayer aims it at
        // whoever deployed it. The anchor's own rotation is deliberately not inherited: it would
        // be a second, unsynced source of orientation.
        //
        // Copying the prop's rotation isn't enough, because the bones are copied in LOCAL space:
        // wherever the source's animator root points leaks into the result. On the deploying
        // player's client that is their real facing. On everyone else's it is derived back from the
        // hips, and can carry a constant offset on rigs with an Armature node between the two.
        //
        // So measure which way the body actually faces from bone world positions, which are correct
        // on every client precisely because the visible avatar is, and cancel the root against that.
        Quaternion sourceRotation = sourceTransform.rotation;
        bool measuredFacing = TryMeasureBodyFacing(sourceAnimator, out Quaternion sourceFacing);
        cloneTransform.rotation = measuredFacing
            ? transform.rotation * Quaternion.Inverse(sourceFacing) * sourceRotation
            : transform.rotation;

        // Basis shrinks the local player's head to nothing while drawing their first person view.
        // It is normally back by now; this makes sure the copy never ends up headless.
        if (clonedPlayer.IsLocal && cloneAnimator != null)
        {
            Transform head = cloneAnimator.GetBoneTransform(HumanBodyBones.Head);
            if (head != null)
            {
                head.localScale = BasisLocalAvatarDriver.HeadScale;
            }
        }

        CacheSilhouetteBones(cloneAnimator);
        BindSync();

        Debug.Log("[CozyClone] Clone built: " + transformSync.PairCount + " transforms, " + skinnedCount
            + " skinned and " + (rendererCount - skinnedCount) + " rigid renderers, " + blendshapeSync.MeshCount
            + " blendshape meshes. Prop rotation " + transform.rotation + ", measured facing "
            + (measuredFacing ? sourceFacing.ToString() : "none") + ", source avatar is "
            + (clonedPlayer.IsLocal ? "local." : "remote."));
    }

    /// <summary>
    /// Pair the source and the copy up, and hand the per-frame work to the native shims. The copy's
    /// skinned meshes act as a visibility gate so nothing is copied while it's off screen, and
    /// 'this' owns the syncs' lifetime, so they unhook themselves if the prop dies without
    /// OnDestroy getting a chance to run.
    /// </summary>
    private void BindSync()
    {
        // Both hierarchies list in the same depth-first order, so index i is the same bone in each.
        Transform[] sourceBones = sourceTransform.GetComponentsInChildren<Transform>(true);
        Transform[] cloneBones = cloneTransform.GetComponentsInChildren<Transform>(true);
        if (sourceBones.Length != cloneBones.Length)
        {
            Debug.LogWarning("[CozyClone] Hierarchy mismatch (" + sourceBones.Length + " vs " + cloneBones.Length + "); pairing what matches.");
            List<Transform> from = new List<Transform>();
            List<Transform> to = new List<Transform>();
            PairChildren(sourceTransform, cloneTransform, from, to);
            sourceBones = from.ToArray();
            cloneBones = to.ToArray();
        }
        else
        {
            // Entry 0 is the root, which BuildClone places itself. The shim skips null pairs.
            sourceBones[0] = null;
            cloneBones[0] = null;
        }

        SkinnedMeshRenderer[] sourceSkinned = sourceTransform.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        SkinnedMeshRenderer[] cloneSkinned = cloneTransform.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        MeshRenderer[] sourceRigid = sourceTransform.GetComponentsInChildren<MeshRenderer>(true);
        MeshRenderer[] cloneRigid = cloneTransform.GetComponentsInChildren<MeshRenderer>(true);
        skinnedCount = sourceSkinned.Length < cloneSkinned.Length ? sourceSkinned.Length : cloneSkinned.Length;
        int rigidCount = sourceRigid.Length < cloneRigid.Length ? sourceRigid.Length : cloneRigid.Length;
        if (sourceSkinned.Length != cloneSkinned.Length || sourceRigid.Length != cloneRigid.Length)
        {
            Debug.LogWarning("[CozyClone] Renderer count mismatch; pairing what matches.");
        }

        rendererCount = skinnedCount + rigidCount;
        sourceRenderers = new Renderer[rendererCount];
        cloneRenderers = new Renderer[rendererCount];
        rendererVisible = new int[rendererCount];
        for (int i = 0; i < skinnedCount; i++)
        {
            sourceRenderers[i] = sourceSkinned[i];
            cloneRenderers[i] = cloneSkinned[i];
            // Bounds authored for the avatar's own rig confuse culling once the copy is moved.
            cloneSkinned[i].updateWhenOffscreen = true;
        }
        for (int i = 0; i < rigidCount; i++)
        {
            sourceRenderers[skinnedCount + i] = sourceRigid[i];
            cloneRenderers[skinnedCount + i] = cloneRigid[i];
        }
        for (int i = 0; i < rendererCount; i++)
        {
            // Instantiate already matched the copy to the source, so just record where it starts.
            rendererVisible[i] = IsShown(sourceRenderers[i]) ? 1 : 0;
        }

        // Position and rotation only: Instantiate already copied bone scale and nothing animates it.
        if (transformSync == null)
        {
            transformSync = new Basis.Shims.BasisTransformSyncShim();
        }
        transformSync.Channels = Basis.Shims.BasisTransformSyncShim.ChannelPose;
        transformSync.Space = Basis.Shims.BasisTransformSyncShim.SpaceLocal;
        transformSync.SetVisibilityGate(cloneSkinned);
        transformSync.BindTransforms(sourceBones, cloneBones, this);

        // Face tracking, visemes and expressions.
        if (blendshapeSync == null)
        {
            blendshapeSync = new Basis.Shims.BasisBlendShapeSyncShim();
        }
        blendshapeSync.Epsilon = BlendshapeEpsilon;
        blendshapeSync.SetVisibilityGate(cloneSkinned);
        blendshapeSync.BindMeshes(sourceSkinned, cloneSkinned, this);
    }

    private void DestroyClone()
    {
        // Unbind before the clone goes away, so the shims never spend a frame walking transforms
        // that are being destroyed. The next build rebinds them.
        if (transformSync != null)
        {
            transformSync.Unbind();
        }
        if (blendshapeSync != null)
        {
            blendshapeSync.Unbind();
        }
        if (cloneRoot != null)
        {
            Object.Destroy(cloneRoot);
        }
        sourceRoot = null;
        sourceTransform = null;
        cloneRoot = null;
        cloneTransform = null;
        sourceRenderers = null;
        cloneRenderers = null;
        rendererVisible = null;
        rendererCount = 0;
        skinnedCount = 0;
        silhouetteBones = null;
        silhouettePositions = null;
        silhouetteCount = 0;
    }

    /// <summary>
    /// Follow the player resizing their avatar. World scale rather than local, because the node
    /// Basis scales can sit above the Animator this copy was made from.
    /// </summary>
    private void SyncScale()
    {
        Vector3 scale = sourceTransform.lossyScale;
        if (scale == appliedScale)
        {
            return;
        }
        appliedScale = scale;
        cloneTransform.localScale = scale;
    }

    /// <summary>
    /// Follow outfit toggles, whether they switch a renderer or any GameObject above it.
    /// </summary>
    private void SyncVisibility()
    {
        for (int i = 0; i < rendererCount; i++)
        {
            int shown = IsShown(sourceRenderers[i]) ? 1 : 0;
            if (shown == rendererVisible[i])
            {
                continue;
            }
            rendererVisible[i] = shown;
            Renderer target = cloneRenderers[i];
            if (target == null)
            {
                continue;
            }
            target.enabled = shown == 1;
            if (shown == 1)
            {
                ActivateUpToRoot(target.transform);
            }
        }
    }

    private bool IsShown(Renderer renderer)
    {
        return renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy;
    }

    /// <summary>
    /// The copy may have been made while this part of the outfit was switched off, leaving inactive
    /// objects above the renderer. Everything on this path is active on the source.
    /// </summary>
    private void ActivateUpToRoot(Transform node)
    {
        while (node != null && node != cloneTransform)
        {
            GameObject nodeObject = node.gameObject;
            if (!nodeObject.activeSelf)
            {
                nodeObject.SetActive(true);
            }
            node = node.parent;
        }
    }

    /// <summary>
    /// Resize the grab BoxCollider around the clone, plus the pickup's hover highlight (Basis only
    /// sizes that once, at Start).
    ///
    /// Measured from the dozen humanoid silhouette bones, which is cheap enough to redo as the pose
    /// changes. Deliberately not renderer.bounds on the skinned meshes: with updateWhenOffscreen on
    /// those are a loose per-bone union, and plenty of avatars ship oversized bounds, which blows
    /// the box up well past the visible body. Rigid accessories are the exception, their bounds are
    /// tight. A rig with no humanoid mapping falls back to the authored mesh bounds.
    ///
    /// The maths is on plain floats because those stay inside the interpreter, where a Vector3
    /// operator costs about as much as a Unity call.
    /// </summary>
    private void FitGrabCollider()
    {
        if (grabCollider == null)
        {
            return;
        }

        // World to prop-local by hand: project onto the prop's axes and divide out its scale.
        Transform root = transform;
        Vector3 origin = root.position;
        Vector3 scale = root.lossyScale;
        if (scale.x == 0f || scale.y == 0f || scale.z == 0f)
        {
            return;
        }
        Vector3 right = root.right;
        Vector3 up = root.up;
        Vector3 forward = root.forward;
        float ox = origin.x;
        float oy = origin.y;
        float oz = origin.z;
        float rx = right.x / scale.x;
        float ry = right.y / scale.x;
        float rz = right.z / scale.x;
        float ux = up.x / scale.y;
        float uy = up.y / scale.y;
        float uz = up.z / scale.y;
        float fx = forward.x / scale.z;
        float fy = forward.y / scale.z;
        float fz = forward.z / scale.z;

        fitAny = false;
        if (silhouetteCount > 0)
        {
            Basis.Shims.BasisTransformBatchShim.GetPositions(silhouetteBones, silhouettePositions);
            for (int i = 0; i < silhouetteCount; i++)
            {
                float dx = silhouettePositions[i * 3] - ox;
                float dy = silhouettePositions[i * 3 + 1] - oy;
                float dz = silhouettePositions[i * 3 + 2] - oz;
                Include(dx * rx + dy * ry + dz * rz, dx * ux + dy * uy + dz * uz, dx * fx + dy * fy + dz * fz, 0f, 0f, 0f);
            }
        }
        else
        {
            IncludeMeshBounds(root);
        }

        for (int i = skinnedCount; i < rendererCount; i++)
        {
            if (rendererVisible[i] == 0 || cloneRenderers[i] == null)
            {
                continue;
            }
            Bounds bounds = cloneRenderers[i].bounds;
            Vector3 center = bounds.center;
            Vector3 extents = bounds.extents;
            float ex = extents.x;
            float ey = extents.y;
            float ez = extents.z;
            if (ex + ey + ez < 1e-4f)
            {
                continue;
            }
            float dx = center.x - ox;
            float dy = center.y - oy;
            float dz = center.z - oz;
            Include(dx * rx + dy * ry + dz * rz, dx * ux + dy * uy + dz * uz, dx * fx + dy * fy + dz * fz,
                Abs(rx) * ex + Abs(ry) * ey + Abs(rz) * ez,
                Abs(ux) * ex + Abs(uy) * ey + Abs(uz) * ez,
                Abs(fx) * ex + Abs(fy) * ey + Abs(fz) * ez);
        }
        if (!fitAny)
        {
            return; // nothing measurable yet, retry next poll
        }

        // The mesh reaches well past these bones. The Head bone sits at the base of the skull and
        // there are no toes or fingertips in the silhouette set, so that path needs more padding
        // than the mesh-bounds one. This is the dial to turn: raise it if the clone pokes out of
        // the box, lower it if the box feels loose.
        float longest = maxX - minX;
        if (maxY - minY > longest)
        {
            longest = maxY - minY;
        }
        if (maxZ - minZ > longest)
        {
            longest = maxZ - minZ;
        }
        float margin = silhouetteCount > 0 ? longest * 0.14f + 0.04f : longest * 0.08f + 0.02f;
        minX -= margin;
        minY -= margin;
        minZ -= margin;
        maxX += margin;
        maxY += margin;
        maxZ += margin;

        // The library rests the prop's origin on whatever surface you aim at, so trim off what's
        // below it. Shifting the box up instead leaves dead space above the clone's head.
        if (minY < 0.005f && maxY > 0.05f)
        {
            minY = 0.005f;
        }

        // Basis builds the highlight in the pickup's Start: a "HighlightClone" object under the prop
        // with one cube per collider. Move the cubes, not the wrapper, whose offset would stack.
        bool foundHighlight = false;
        if (highlight == null)
        {
            highlight = root.Find("HighlightClone");
            foundHighlight = highlight != null;
        }

        if (!foundHighlight
            && Abs(minX - fitMinX) < FitEpsilon && Abs(minY - fitMinY) < FitEpsilon && Abs(minZ - fitMinZ) < FitEpsilon
            && Abs(maxX - fitMaxX) < FitEpsilon && Abs(maxY - fitMaxY) < FitEpsilon && Abs(maxZ - fitMaxZ) < FitEpsilon)
        {
            return;
        }
        fitMinX = minX;
        fitMinY = minY;
        fitMinZ = minZ;
        fitMaxX = maxX;
        fitMaxY = maxY;
        fitMaxZ = maxZ;

        Vector3 boxCenter = new Vector3((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
        Vector3 boxSize = new Vector3(maxX - minX, maxY - minY, maxZ - minZ);
        grabCollider.center = boxCenter;
        grabCollider.size = boxSize;

        if (highlight == null)
        {
            return;
        }
        if (foundHighlight)
        {
            highlight.localPosition = Vector3.zero;
            highlight.localRotation = Quaternion.identity;
            highlight.localScale = Vector3.one;
        }
        int cubes = highlight.childCount;
        for (int i = 0; i < cubes; i++)
        {
            Transform cube = highlight.GetChild(i);
            cube.localPosition = boxCenter;
            cube.localRotation = Quaternion.identity;
            cube.localScale = boxSize;
        }
    }

    /// <summary>
    /// Fallback for a rig with no humanoid mapping: authored mesh extents. Transformed by the
    /// renderer's own transform, not by rootBone: sharedMesh.bounds is in mesh space, and going
    /// through rootBone (usually the hips) would lift the whole box by the hip height.
    /// </summary>
    private void IncludeMeshBounds(Transform root)
    {
        for (int m = 0; m < skinnedCount; m++)
        {
            if (rendererVisible[m] == 0 || cloneRenderers[m] == null)
            {
                continue;
            }
            Mesh shared = ((SkinnedMeshRenderer)cloneRenderers[m]).sharedMesh;
            if (shared == null)
            {
                continue;
            }
            Bounds bounds = shared.bounds;
            Vector3 low = bounds.min;
            Vector3 high = bounds.max;
            Transform meshTransform = cloneRenderers[m].transform;
            for (int c = 0; c < 8; c++)
            {
                Vector3 corner = new Vector3(
                    (c & 1) == 0 ? low.x : high.x,
                    (c & 2) == 0 ? low.y : high.y,
                    (c & 4) == 0 ? low.z : high.z);
                Vector3 local = root.InverseTransformPoint(meshTransform.TransformPoint(corner));
                Include(local.x, local.y, local.z, 0f, 0f, 0f);
            }
        }
    }

    /// <summary>Grow the box being measured to cover a prop-local centre and half size.</summary>
    private void Include(float x, float y, float z, float halfX, float halfY, float halfZ)
    {
        if (!fitAny)
        {
            fitAny = true;
            minX = x - halfX;
            minY = y - halfY;
            minZ = z - halfZ;
            maxX = x + halfX;
            maxY = y + halfY;
            maxZ = z + halfZ;
            return;
        }
        if (x - halfX < minX)
        {
            minX = x - halfX;
        }
        if (y - halfY < minY)
        {
            minY = y - halfY;
        }
        if (z - halfZ < minZ)
        {
            minZ = z - halfZ;
        }
        if (x + halfX > maxX)
        {
            maxX = x + halfX;
        }
        if (y + halfY > maxY)
        {
            maxY = y + halfY;
        }
        if (z + halfZ > maxZ)
        {
            maxZ = z + halfZ;
        }
    }

    private float Abs(float value)
    {
        return value < 0f ? -value : value;
    }

    /// <summary>
    /// The sanitizer drops non-whitelisted scripts but leaves the functional components behind:
    /// Animator, colliders, rigidbodies, cloth, audio, lights, particles. A display-only copy has no
    /// business carrying any of that, so keep the transforms and mesh renderers and destroy the rest.
    ///
    /// Jiggle rigs stay if keepJiggles is on. The pose sync still writes the source's already
    /// jiggled bones underneath them, so the copy's own motion adds to the source's.
    ///
    /// Three passes, because RequireComponent chains have to come apart in a legal order: a joint
    /// needs its rigidbody, so taking the rigidbody first makes Unity complain.
    /// </summary>
    private void StripCloneComponents()
    {
        Component[] components = cloneTransform.GetComponentsInChildren<Component>(true);
        List<Component> colliders = new List<Component>();
        List<Component> rigidbodies = new List<Component>();
        for (int i = 0; i < components.Length; i++)
        {
            Component c = components[i];
            if (c is Transform || c is SkinnedMeshRenderer || c is MeshRenderer || c is MeshFilter)
            {
                continue;
            }
            if (c is Collider)
            {
                colliders.Add(c);
            }
            else if (c is Rigidbody)
            {
                rigidbodies.Add(c);
            }
            else if (c != null && !(keepJiggles && c.ToString().EndsWith(JiggleRigSuffix)))
            {
                Object.Destroy(c);
            }
        }
        for (int i = 0; i < colliders.Count; i++)
        {
            Object.Destroy(colliders[i]);
        }
        for (int i = 0; i < rigidbodies.Count; i++)
        {
            Object.Destroy(rigidbodies[i]);
        }
    }

    /// <summary>
    /// Cache the handful of humanoid bones the grab box gets measured from.
    ///
    /// Spelled out one call at a time instead of looping over a HumanBodyBones[]. Writing an enum
    /// into an array goes through Array.SetValue in the sandbox interpreter, which won't convert
    /// the int to the enum type and throws.
    /// </summary>
    private void CacheSilhouetteBones(Animator cloneAnimator)
    {
        if (cloneAnimator == null)
        {
            return;
        }

        List<Transform> bones = new List<Transform>();
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.Hips);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.Spine);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.Chest);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.Head);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.LeftUpperArm);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.RightUpperArm);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.LeftHand);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.RightHand);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.LeftLowerLeg);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.RightLowerLeg);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.LeftFoot);
        AddSilhouetteBone(bones, cloneAnimator, HumanBodyBones.RightFoot);

        silhouetteBones = bones.ToArray();
        silhouetteCount = silhouetteBones.Length;
        silhouettePositions = new float[silhouetteCount * 3];
    }

    private void AddSilhouetteBone(List<Transform> into, Animator animator, HumanBodyBones bone)
    {
        Transform t = animator.GetBoneTransform(bone);
        if (t != null)
        {
            into.Add(t);
        }
    }

    /// <summary>
    /// Which way the avatar's body faces in the world, as an upright rotation. Fails on a rig with
    /// no usable humanoid mapping, or while the body is folded up enough that there's no heading to
    /// read; BuildClone falls back to the prop's rotation on its own.
    ///
    /// Measured from the world POSITIONS of a pair of mirrored bones rather than from any bone's
    /// rotation or the animator root. Positions are the one thing that's right on every client:
    /// they have to be, or the avatar wouldn't look right either. Bone rotations carry each rig's
    /// own bind offsets, and the animator root is only derived on remote avatars.
    ///
    /// Deliberately yaw only, with world up rather than the spine direction. The copy is meant to
    /// stand up, and any lean the player has is left in the pose where it belongs instead of
    /// tipping the whole copy over.
    /// </summary>
    private bool TryMeasureBodyFacing(Animator animator, out Quaternion facing)
    {
        facing = Quaternion.identity;

        // Hips first: legs stay put under arm poses. Shoulders are the fallback for a rig that
        // mapped arms but not legs.
        Transform left = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
        Transform right = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
        if (left == null || right == null)
        {
            left = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
            right = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
        }
        if (left == null || right == null)
        {
            return false;
        }

        Vector3 across = right.position - left.position;
        across.y = 0f;
        if (across.sqrMagnitude < FacingEpsilonSqr)
        {
            return false;
        }

        facing = Quaternion.LookRotation(Vector3.Cross(across.normalized, Vector3.up), Vector3.up);
        return true;
    }

    private void PairChildren(Transform src, Transform dst, List<Transform> outSrc, List<Transform> outDst)
    {
        int count = src.childCount < dst.childCount ? src.childCount : dst.childCount;
        for (int i = 0; i < count; i++)
        {
            Transform s = src.GetChild(i);
            Transform d = dst.GetChild(i);
            outSrc.Add(s);
            outDst.Add(d);
            PairChildren(s, d, outSrc, outDst);
        }
    }

    private void OnDestroy()
    {
        DestroyClone();
        if (transformSync != null)
        {
            transformSync.Dispose();
            transformSync = null;
        }
        if (blendshapeSync != null)
        {
            blendshapeSync.Dispose();
            blendshapeSync = null;
        }
    }
}
