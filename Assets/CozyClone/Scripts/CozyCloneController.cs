using Cilbox;
using System.Collections.Generic;
using Basis.Scripts.BasisSdk.Players;
using Basis.Scripts.Drivers;
using Basis.Scripts.Networking;
using UnityEngine;
using BasisNetworkPlayer = Basis.Scripts.Networking.NetworkedAvatar.BasisNetworkPlayer;
using DeliveryMethod = Basis.Network.Core.DeliveryMethod;

/// <summary>
/// Spawns a copy of the deploying player's avatar under this prop and keeps it in
/// sync every frame: bone pose, face blendshapes and outfit toggles (GameObject
/// active / Renderer enabled). Everyone in the instance sees the same copy, and
/// it can be picked up and carried around.
///
/// Runs inside the Cilbox prop sandbox, so it sticks to whitelisted APIs. The
/// expensive per-frame work is handed off to the native transformSync and
/// blendshapeSync shims; see BuildClone.
/// </summary>
[Cilboxable]
public sealed class CozyCloneController : MonoBehaviour
{
    [Header("Wiring")]
    [Tooltip("Anchor the avatar copy hangs under. Its position offsets the copy from the prop origin (the copy's feet sit at the anchor); its rotation is deliberately ignored, see BuildClone.")]
    public Transform displayRoot;

    [Header("Display")]

    private const float HiddenScaleSqr = 1e-6f;
    private const float BlendshapeEpsilon = 0.01f;

    // Shortest hip/shoulder span worth reading a heading off, squared. Well under any real avatar's
    // (a hip span is tens of centimetres) and above the noise on a body folded side-on to the floor.
    private const float FacingEpsilonSqr = 1e-6f;

    private GameObject cloneRoot;

    private Transform[] sourceBones;
    private Transform[] cloneBones;
    private int[] headSubtree;
    private int boneCount;

    private Transform[] silhouetteBones;
    private int silhouetteCount;

    private const int RefitInterval = 4;
    private int refitCountdown;

    // How many polls to spend looking for the player who deployed the prop, one per
    // RefitInterval frames. Generous, because a prop can finish loading before the player
    // list has caught up with whoever spawned it.
    private const int MaxCreatorPolls = 500;

    private Basis.Shims.BasisTransformSyncShim transformSync;
    private Basis.Shims.BasisBlendShapeSyncShim blendshapeSync;

    private SkinnedMeshRenderer[] sourceMeshes;
    private SkinnedMeshRenderer[] cloneMeshes;
    private int meshCount;

    private GameObject[] sourceObjects;
    private GameObject[] cloneObjects;
    private int[] lastActive;

    private Renderer[] sourceRenderers;
    private Renderer[] cloneRenderers;
    private int[] lastRendererEnabled;
    private int rendererCount;

    [Tooltip("The prop's pickup sync component. Not read for the clone's identity; see FindCreatorUuid.")]
    public Basis.BasisNetworkBehaviour pickupNet;
    private Basis.BasisNetworkShim shim;
    private Basis.Shims.BasisAvatarShim avatarShim;
    private Basis.Shims.BasisAvatarSwitchShim avatarSwitchWatcher;
    private IBasisPlayer switchWatcherPlayer;
    private bool torndown;
    private BoxCollider grabCollider;
    private bool sawForeignOwner;
    private int ownedPolls;
    private int unownedPolls;
    private int networklessPolls;
    private float lastPingScaleY = 1f;
    private float lastPingTime;
    private bool sourceIsRemote;
    private int farPolls;
    private string creatorUuid;
    private bool waitingForCreator;
    private int creatorPolls;

    private void Start()
    {
        // Props free-fall when spawned, and with discrete collision a fast box
        // tunnels straight through a thin floor. Speculative CCD stops that and is
        // fine on both the owner's dynamic body and the kinematic remote copies.
        if (TryGetComponent<Rigidbody>(out Rigidbody rigidbody))
        {
            rigidbody.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        }

        // Cache the grab box once; FitGrabCollider resizes it around each build.
        if (TryGetComponent<BoxCollider>(out BoxCollider box))
        {
            grabCollider = box;
        }

        // Our own network component, added on top of the ones the prop already carries. Used
        // for the join and leave callbacks and for prop messages, not for deciding who to clone.
        shim = Basis.SafeUtil.MakeNetworkable(this);
        if (shim != null)
        {
            shim.NetworkMessageReceived += OnNetworkMessage;
            shim.PlayerJoined += OnPlayerJoined;
            shim.PlayerLeft += OnPlayerLeft;
        }

        if (BasisNetworkConnection.LocalPlayerIsConnected)
        {
            waitingForCreator = true;
            TryResolveCreator();
        }
        else
        {
            ClonedPlayer = BasisLocalPlayer.Instance;
            HookAvatar();
        }
    }

    /// <summary>
    /// Find the player who deployed this prop and start cloning them. Returns false while that
    /// isn't known yet; callers retry.
    ///
    /// Not driven off network ownership, which is what used to make this clone the wrong person:
    /// the shim MakeNetworkable adds has no identity of its own, so it invents one, and the
    /// server awards ownership of an invented id to whichever client asks about it first. The
    /// creator UUID below is the same answer on every client with no race to lose.
    /// </summary>
    private bool TryResolveCreator()
    {
        creatorUuid = FindCreatorUuid();
        // TryGetPlayerByUUID already treats a null or empty UUID as a miss.
        if (!BasisNetworkPlayers.TryGetPlayerByUUID(creatorUuid, out BasisNetworkPlayer creator))
        {
            return false;
        }

        if (!creator.TryGetPlayer(out ClonedPlayer))
        {
            return false;
        }

        waitingForCreator = false;
        Debug.Log("[CozyClone] Cloning the player who deployed this prop; they are "
            + (ClonedPlayer.IsLocal ? "the local player." : "someone else in the instance."));
        HookAvatar();
        return true;
    }

    /// <summary>
    /// The UUID of whoever deployed this prop, or null while it isn't available yet.
    ///
    /// Every content component on the prop has content information, but only one of them has the
    /// spawn's: BasisNetworkSpawnItem gives it to the first one on the object, which here is the
    /// BasisProp marker rather than pickupNet. The rest fall back to making up an identifier from
    /// their hierarchy path, and that fallback leaves the creator empty. So this scans for one
    /// that actually names a creator instead of trusting a particular component to have it.
    /// </summary>
    private string FindCreatorUuid()
    {
        BasisNetworkContentBase[] content = GetComponents<BasisNetworkContentBase>();
        int count = content != null ? content.Length : 0;
        for (int i = 0; i < count; i++)
        {
            BasisNetworkContentBase candidate = content[i];
            if (candidate == null)
            {
                continue;
            }
            if (!candidate.TryGetIdentifier(out BasisNetworkContentBase.BasisContentInformation information))
            {
                continue;
            }
            if (string.IsNullOrEmpty(information.UUIDOfCreator))
            {
                continue;
            }
            return information.UUIDOfCreator;
        }
        return null;
    }

    /// <summary>
    /// Out of retries, so say which of the two ways this failed, and list what each content
    /// component on the prop is holding. A component with a creator but no matching player means
    /// they left; no creator anywhere means the prop never came through the network spawn path,
    /// and the made-up identifiers (a hierarchy path rather than a spawn ID) are the tell.
    /// </summary>
    private void LogCreatorGiveUp()
    {
        string reason = string.IsNullOrEmpty(creatorUuid)
            ? "nothing on the prop says who deployed it"
            : "the player who deployed it (" + creatorUuid + ") never turned up in this instance";

        string report = "";
        BasisNetworkContentBase[] content = GetComponents<BasisNetworkContentBase>();
        int count = content != null ? content.Length : 0;
        for (int i = 0; i < count; i++)
        {
            BasisNetworkContentBase candidate = content[i];
            if (candidate == null)
            {
                continue;
            }
            if (!candidate.TryGetIdentifier(out BasisNetworkContentBase.BasisContentInformation information))
            {
                report += "\n    no identifier yet";
                continue;
            }
            report += "\n    ID '" + information.LoadedNetID + "', deployed by "
                + (string.IsNullOrEmpty(information.UUIDOfCreator) ? "nobody it knows of" : information.UUIDOfCreator);
        }

        Debug.LogWarning("[CozyClone] Giving up on cloning anyone: " + reason + "."
            + "\n  What the prop's content components are holding:" + report);
    }

    /// <summary>
    /// Throw away the current copy and build a fresh one. Safe to call repeatedly.
    /// </summary>
    public void GenerateClone()
    {
        DestroyClone();
        BuildClone();
        // Fit once now; LateUpdate keeps it in step with the pose from here.
        refitCountdown = 0;
        FitGrabCollider();
        refitCountdown = RefitInterval;
    }

    /// <summary>
    /// Someone joined. Catches the case where the prop loads before the player who deployed it
    /// does; the poll in LateUpdate covers everyone who was already here.
    /// </summary>
    private void OnPlayerJoined(BasisNetworkPlayer player)
    {
        if (torndown || !waitingForCreator)
        {
            return;
        }
        TryResolveCreator();
    }

    /// <summary>
    /// Someone left. If it's the player we're cloning there's nothing left to mirror, so tear
    /// the copy down. The prop itself stays if it was spawned to persist.
    /// </summary>
    private void OnPlayerLeft(BasisNetworkPlayer player)
    {
        if (torndown || player == null || ClonedPlayer == null)
        {
            return;
        }
        if (player.TryGetPlayer(out IBasisPlayer left) && left == ClonedPlayer)
        {
            ReleaseClonedPlayer();
        }
    }

    /// <summary>
    /// Subscribe to the cloned player's avatar-ready callback so the clone and its
    /// cached arrays get rebuilt when their avatar loads, instead of polling for it.
    ///
    /// OnAvatarReady is a delegate property rather than a real C# event, which is the
    /// only reason the sandbox can subscribe to it. Assigning it also fires straight
    /// away if the avatar is already loaded, so this drives the first build too.
    /// </summary>
    private void HookAvatar()
    {
        if (ClonedPlayer == null)
        {
            return;
        }

        // Watch for avatar swaps. The OnAvatarReady hook below can't cover this,
        // because its shim lives on the avatar GameObject and that gets destroyed
        // on a swap. This watcher hangs off the player instead, so it survives.
        EnsureSwitchWatcher();

        // The shim has to live on the avatar's GameObject, so there's nothing to hook
        // until the avatar exists. Try the build anyway (it bails safely) and let a
        // later HookAvatar from the switch watcher pick things up.
        if (ClonedPlayer.BasisAvatar == null || ClonedPlayer.BasisAvatar.Animator == null)
        {
            GenerateClone();
            return;
        }

        GameObject avatarObject = ClonedPlayer.BasisAvatar.Animator.gameObject;
        Basis.Shims.BasisAvatarShim shimOnAvatar = avatarObject.GetComponent<Basis.Shims.BasisAvatarShim>();
        if (shimOnAvatar == avatarShim)
        {
            // Same avatar as last time, already subscribed. Just rebuild.
            GenerateClone();
            return;
        }

        if (avatarShim != null)
        {
            avatarShim.OnAvatarReady -= OnAvatarReady;
        }
        avatarShim = shimOnAvatar;
        if (avatarShim != null)
        {
            // Avatar already loaded: this fires the callback now and builds.
            // Still loading: it builds when the callback comes in.
            avatarShim.OnAvatarReady += OnAvatarReady;
        }
    }

    /// <summary>Avatar finished loading. Rebuild the clone and its caches.</summary>
    private void OnAvatarReady(bool isOwner)
    {
        // Unsubscribing doesn't always take inside the sandbox (the -= may not match
        // the wrapper it added), so guard against a stale callback rebuilding a prop
        // that's already been destroyed.
        if (torndown)
        {
            return;
        }
        GenerateClone();
    }

    /// <summary>
    /// Hook the avatar-switch notification for the current ClonedPlayer, once per
    /// player. OnAvatarSwitched on the player is a real C# event, which the sandbox
    /// can't subscribe to, so the shim does it natively and re-exposes it as a
    /// delegate we can add to.
    /// </summary>
    private void EnsureSwitchWatcher()
    {
        if (switchWatcherPlayer == ClonedPlayer)
        {
            return;
        }

        if (avatarSwitchWatcher != null)
        {
            avatarSwitchWatcher.Switched -= OnPlayerAvatarSwitched;
            avatarSwitchWatcher.Dispose();
            avatarSwitchWatcher = null;
        }

        switchWatcherPlayer = ClonedPlayer;
        if (switchWatcherPlayer != null)
        {
            avatarSwitchWatcher = new Basis.Shims.BasisAvatarSwitchShim(switchWatcherPlayer);
            avatarSwitchWatcher.Switched += OnPlayerAvatarSwitched;
        }
    }

    /// <summary>
    /// The player swapped avatars. Every bone we cached now points at a destroyed
    /// transform, so hook the new avatar and rebuild from scratch.
    /// </summary>
    private void OnPlayerAvatarSwitched()
    {
        if (torndown)
        {
            return;
        }
        HookAvatar();
    }

    /// <summary>
    /// The player this prop mirrors: whoever deployed it. Set once resolved and only
    /// cleared when they leave; grabbing the prop doesn't retarget it.
    /// </summary>
    public IBasisPlayer ClonedPlayer;

    /// <summary>
    /// Nobody left to clone, so unhook everything and tear the copy down.
    /// </summary>
    private void ReleaseClonedPlayer()
    {
        ClonedPlayer = null;
        waitingForCreator = false;
        if (avatarShim != null)
        {
            avatarShim.OnAvatarReady -= OnAvatarReady;
            avatarShim = null;
        }
        if (avatarSwitchWatcher != null)
        {
            avatarSwitchWatcher.Switched -= OnPlayerAvatarSwitched;
            avatarSwitchWatcher.Dispose();
            avatarSwitchWatcher = null;
        }
        switchWatcherPlayer = null;
        DestroyClone();
    }

    /// <summary>
    /// Resize the grab BoxCollider around the clone, plus the pickup's hover highlight
    /// (Basis only sizes that once, at Start).
    ///
    /// Measured from the dozen humanoid silhouette bones rather than the full bind
    /// skeleton, which is cheap enough to redo every few frames so the box follows the
    /// pose instead of freezing at whatever pose the avatar had when it spawned.
    ///
    /// If the rig has no usable humanoid mapping, fall back to sharedMesh.bounds. Those
    /// cover any pose but come out arm-span wide. Deliberately not renderer.bounds on the
    /// skinned meshes: with updateWhenOffscreen on, those are a loose per-bone union, and
    /// plenty of avatars ship oversized bounds anyway, which blows the box up well past
    /// the visible body. Rigid accessories are the exception, their bounds are tight.
    /// </summary>
    private void FitGrabCollider()
    {
        if (grabCollider == null || cloneRoot == null)
        {
            return;
        }

        Transform root = transform;
        bool any = false;
        Vector3 mn = Vector3.zero;
        Vector3 mx = Vector3.zero;
        int meshesMeasured = 0;

        // Main pass: the clone's silhouette bones, in prop-local space.
        for (int i = 0; i < silhouetteCount; i++)
        {
            Transform bone = silhouetteBones[i];
            if (bone == null)
            {
                continue;
            }
            Vector3 local = root.InverseTransformPoint(bone.position);
            if (!any)
            {
                mn = local;
                mx = local;
                any = true;
            }
            else
            {
                mn = Vector3.Min(mn, local);
                mx = Vector3.Max(mx, local);
            }
        }
        bool usedSilhouette = any;

        // Fallback for a rig with no humanoid mapping: authored mesh extents.
        //
        // Transform these by the renderer's own transform, not by rootBone.
        // sharedMesh.bounds is in mesh space, and a body mesh is authored around the avatar
        // root with the feet near the origin, so going through rootBone (usually the hips)
        // lifts the whole box by the hip height. mesh.localBounds is the rootBone-relative
        // version if you ever need it; the two are not interchangeable.
        for (int m = 0; !usedSilhouette && m < meshCount; m++)
        {
            SkinnedMeshRenderer mesh = cloneMeshes[m];
            if (mesh == null || !mesh.enabled || !mesh.gameObject.activeInHierarchy)
            {
                continue;
            }
            Mesh shared = mesh.sharedMesh;
            if (shared == null)
            {
                continue;
            }
            Bounds sharedBounds = shared.bounds;
            Vector3 bmin = sharedBounds.min;
            Vector3 bmax = sharedBounds.max;
            if ((bmax - bmin).sqrMagnitude < 1e-8f)
            {
                continue;
            }
            meshesMeasured++;
            Transform basis = mesh.transform;
            for (int c = 0; c < 8; c++)
            {
                Vector3 corner = new Vector3(
                    (c & 1) == 0 ? bmin.x : bmax.x,
                    (c & 2) == 0 ? bmin.y : bmax.y,
                    (c & 4) == 0 ? bmin.z : bmax.z);
                Vector3 local = root.InverseTransformPoint(basis.TransformPoint(corner));
                if (!any)
                {
                    mn = local;
                    mx = local;
                    any = true;
                }
                else
                {
                    mn = Vector3.Min(mn, local);
                    mx = Vector3.Max(mx, local);
                }
            }
        }
        bool anyBones = any;

        // Fold in the rigid accessories, their bounds are tight. Skinned bounds only get
        // used here if neither pass above found anything to measure.
        Renderer[] renderers = cloneRoot.transform.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer r = renderers[i];
            if (r == null || !r.gameObject.activeInHierarchy)
            {
                continue;
            }
            if (anyBones && r is SkinnedMeshRenderer)
            {
                continue;
            }
            Bounds b = r.bounds;
            Vector3 bmin = b.min;
            Vector3 bmax = b.max;
            if ((bmax - bmin).sqrMagnitude < 1e-8f)
            {
                continue;
            }
            // World AABB corners into prop-root local space.
            for (int c = 0; c < 8; c++)
            {
                Vector3 corner = new Vector3(
                    (c & 1) == 0 ? bmin.x : bmax.x,
                    (c & 2) == 0 ? bmin.y : bmax.y,
                    (c & 4) == 0 ? bmin.z : bmax.z);
                Vector3 local = root.InverseTransformPoint(corner);
                if (!any)
                {
                    mn = local;
                    mx = local;
                    any = true;
                }
                else
                {
                    mn = Vector3.Min(mn, local);
                    mx = Vector3.Max(mx, local);
                }
            }
        }
        if (!any)
        {
            return; // nothing measurable yet, retry next poll
        }

        // The mesh reaches well past these bones. The Head bone sits at the base of the
        // skull and there are no toes or fingertips in the silhouette set, so that path
        // needs more padding than the mesh-bounds one. This is the dial to turn: raise it
        // if the clone pokes out of the box, lower it if the box feels loose.
        Vector3 extents = mx - mn;
        float longest = Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z));
        float margin = usedSilhouette ? longest * 0.14f + 0.04f : longest * 0.08f + 0.02f;
        Vector3 pad = new Vector3(margin, margin, margin);
        mn -= pad;
        mx += pad;

        // The library rests the prop's origin on whatever surface you aim at (our bundle
        // has no baked render bounds), so a box hanging below the origin spawns inside
        // the floor, and depenetration can fire it straight down through a thin one.
        // Trim off what's below the origin. Shifting the box up instead just leaves the
        // clone stuck to the bottom of the box with dead space above its head.
        if (mn.y < 0.005f && mx.y > 0.05f)
        {
            mn.y = 0.005f;
        }

        Vector3 center = (mn + mx) * 0.5f;
        Vector3 size = mx - mn;

        grabCollider.center = center;
        grabCollider.size = size;

        // Only log the fit done at build time, the periodic ones would spam the console.
        // usedSilhouette=false means the humanoid mapping was no good and we fell back to
        // the arm-span-sized mesh bounds.
        if (refitCountdown == 0)
        {
            Debug.Log("[CozyClone] Grab box fitted: silhouetteBones=" + silhouetteCount
                + " usedSilhouette=" + usedSilhouette + " fallbackMeshes=" + meshesMeasured
                + "/" + meshCount + " size=" + size + " center=" + center);
        }

        // Basis builds the hover highlight once at Start: a "HighlightClone" object under
        // the prop root with one cube per collider, sized to that collider as it was at
        // the time (see BasisPickupInteractable.CalculateHighlightRenderers and
        // BasisColliderClone.CloneColliderMesh). We just resized the collider, so move the
        // cubes to match. Move the cubes, not the wrapper: the wrapper's offset stacks
        // with the cubes' own prefab pose and the highlight ends up nowhere near the box.
        Transform highlight = root.Find("HighlightClone");
        if (highlight != null)
        {
            highlight.localPosition = Vector3.zero;
            highlight.localRotation = Quaternion.identity;
            highlight.localScale = Vector3.one;
            int cubes = highlight.childCount;
            for (int i = 0; i < cubes; i++)
            {
                Transform cube = highlight.GetChild(i);
                cube.localPosition = center;
                cube.localRotation = Quaternion.identity;
                cube.localScale = size;
            }
        }

    }

    /// <summary>
    /// Incoming Basis network messages for this prop. Nothing to handle yet.
    /// </summary>
    private void OnNetworkMessage(ushort senderId, byte[] buffer, DeliveryMethod deliveryMethod)
    {

    }

    /// <summary>
    /// The only per-frame work this script does, and on most frames it's a decrement and a
    /// compare. Every RefitInterval frames the grab box gets refitted so it keeps up with
    /// the pose, and the same cadence retries resolving the player who deployed the prop
    /// while that's still outstanding.
    ///
    /// Don't add continuous copying here. Pose belongs in transformSync and face shapes in
    /// blendshapeSync, both of which run natively. Everything in this script goes through
    /// the sandbox interpreter, so a per-frame loop over a full skeleton costs milliseconds
    /// a frame on its own.
    /// </summary>
    private void LateUpdate()
    {
        refitCountdown--;
        if (refitCountdown > 0)
        {
            return;
        }
        refitCountdown = RefitInterval;

        if (waitingForCreator)
        {
            creatorPolls++;
            if (creatorPolls > MaxCreatorPolls)
            {
                waitingForCreator = false;
                LogCreatorGiveUp();
            }
            else
            {
                TryResolveCreator();
            }
        }

        if (cloneRoot == null)
        {
            return;
        }
        FitGrabCollider();
    }

    private void BuildClone()
    {
        // ClonedPlayer isn't set until the prop's creator resolves, and their avatar may
        // still be loading after that. Nothing to clone yet either way.
        if (ClonedPlayer == null || ClonedPlayer.BasisAvatar == null || ClonedPlayer.BasisAvatar.Animator == null)
        {
            Debug.LogWarning("[CozyClone] No cloned player/avatar yet; deferring clone build.");
            return;
        }

        var sourceRoot = ClonedPlayer.BasisAvatar.Animator.gameObject;

        // The sandbox routes Instantiate through the content sanitizer, so what comes back
        // is already parented under displayRoot with the non-whitelisted components
        // (avatar drivers, jiggle scripts and so on) stripped out.
        cloneRoot = Object.Instantiate(sourceRoot, displayRoot);
        if (cloneRoot == null)
        {
            Debug.LogError("[CozyClone] Instantiate returned null; cannot build the clone copy.");
            return;
        }

        Transform cloneTransform = cloneRoot.transform;
        StripCloneComponents(cloneTransform);

        // Sit the copy on the anchor, keeping the source avatar's root scale.
        cloneTransform.localPosition = Vector3.zero;
        cloneTransform.localScale = sourceRoot.transform.localScale;

        // Stand the copy up facing the way the prop points. The prop root's rotation is the only
        // part of this the network carries (BasisPickupSyncNetworking syncs it), so every client
        // that agrees on the prop agrees on the copy, and BasisProp's FaceThePlayer aims it at
        // whoever deployed it. The anchor's own rotation is deliberately not inherited: it would
        // be a second, unsynced source of orientation, and a -90 X on it is what used to lay the
        // copy down.
        //
        // Getting there is not just "copy the prop's rotation", because the bones below are copied
        // in LOCAL space: the copy reproduces the source avatar's pose relative to the SOURCE's
        // animator root, so wherever that root points leaks into the result. On the deploying
        // player's own client that root is their real facing. On everyone else's it is
        // BasisRemoteAvatarDriver's derived one — hipsWorldRot * conj(tposeHipsLocalRot), which its
        // own comment calls an approximation that "assumes hips is effectively a child of root".
        // Any rig with an Armature node between root and hips (the usual Blender export) breaks
        // that assumption, and the leftover shows up as a constant rotation, 90 degrees about X for
        // the common case. The remote avatar itself still looks right because Basis snaps its hips
        // in world space, which cancels the error; a copy that re-anchors the pose can't rely on
        // that, so the error landed straight in the copy's orientation on every client except the
        // deploying player's.
        //
        // So measure which way the body actually faces from bone world positions, which are
        // correct on every client precisely because the visible avatar is, and cancel the root out
        // against that. The copy's body then lands on the prop's rotation exactly, whatever the
        // source root happened to be doing.
        Quaternion sourceRootRotation = sourceRoot.transform.rotation;
        bool measuredFacing = TryMeasureBodyFacing(ClonedPlayer.BasisAvatar.Animator, out Quaternion sourceFacing);
        cloneTransform.rotation = measuredFacing
            ? transform.rotation * Quaternion.Inverse(sourceFacing) * sourceRootRotation
            : transform.rotation;

        List<Transform> src = new List<Transform>();
        List<Transform> dst = new List<Transform>();
        PairChildren(sourceRoot.transform, cloneTransform, src, dst);
        sourceBones = src.ToArray();
        cloneBones = dst.ToArray();
        boneCount = sourceBones.Length;

        headSubtree = new int[boneCount];
        Animator sourceAnimator = ClonedPlayer.BasisAvatar.Animator;
        Transform headBone = sourceAnimator != null ? sourceAnimator.GetBoneTransform(HumanBodyBones.Head) : null;
        if (headBone != null)
        {
            for (int i = 0; i < boneCount; i++)
            {
                Transform bone = sourceBones[i];
                // IsChildOf is inclusive: true for the head bone itself and all its descendants.
                headSubtree[i] = (bone != null && bone.IsChildOf(headBone)) ? 1 : 0;
            }
        }

        SetHeadscale(ClonedPlayer, cloneRoot.GetComponent<Animator>());
        // Has to happen here. StripCloneComponents already called Destroy on the clone's
        // Animator and that doesn't take effect until the end of the frame, so this is the
        // last chance to ask it for humanoid bones. The Transforms it hands back stay valid.
        CacheSilhouetteBones(cloneRoot.GetComponent<Animator>());
        ApplyBoneScales();
        PairSkinnedMeshes(cloneTransform, sourceRoot.transform);
        PairToggleTargets(cloneTransform, sourceRoot.transform);

        // Hand the bone pairs to transformSync so the per-frame loop doesn't run in the
        // interpreter. Position and rotation only. Scale is done once in ApplyBoneScales,
        // since rigs author it and animation never touches it. The clone's skinned meshes
        // act as a visibility gate so nothing gets copied while it's off-screen, and 'this'
        // owns the sync's lifetime, so it unhooks itself if the prop dies without OnDestroy
        // getting a chance to run.
        if (transformSync == null)
        {
            transformSync = new Basis.Shims.BasisTransformSyncShim();
        }
        transformSync.Channels = Basis.Shims.BasisTransformSyncShim.ChannelPose;
        transformSync.Space = Basis.Shims.BasisTransformSyncShim.SpaceLocal;
        transformSync.SetVisibilityGate(cloneMeshes);
        transformSync.BindTransforms(sourceBones, cloneBones, this);

        // Face tracking, visemes and expressions. Same deal: blendshapeSync picks out the
        // meshes that actually have shapes and keeps the weight caches on the native side.
        if (blendshapeSync == null)
        {
            blendshapeSync = new Basis.Shims.BasisBlendShapeSyncShim();
        }
        blendshapeSync.Epsilon = BlendshapeEpsilon;
        blendshapeSync.SetVisibilityGate(cloneMeshes);
        blendshapeSync.BindMeshes(sourceMeshes, cloneMeshes, this);

        Debug.Log("[CozyClone] Clone copy built: " + boneCount + " bones, " + meshCount
            + " skinned meshes; " + transformSync.PairCount + " pairs + "
            + blendshapeSync.MeshCount + " blendshape meshes driven natively.");

        // Orientation trail. What has to match across clients is propRoot, plus measuredFacing being
        // True on all of them: that pair is what puts the copy's BODY on the prop's rotation. The
        // other three are expected to differ between the deploying client and everyone else —
        // sourceRoot because a remote avatar's root is only approximated, correction because it
        // cancels exactly that, and clone because it is the product of the two. measuredFacing=False
        // means no humanoid mapping to measure and the correction was skipped, which is the one case
        // that can still leave a client's copy turned the wrong way.
        Debug.Log("[CozyClone] Orientation: propRoot=" + transform.rotation
            + " anchorLocal=" + displayRoot.localRotation
            + " sourceRoot=" + sourceRootRotation
            + " measuredFacing=" + measuredFacing + " " + sourceFacing
            + " correction=" + (measuredFacing ? Quaternion.Inverse(sourceFacing) * sourceRootRotation : Quaternion.identity)
            + " clone=" + cloneTransform.rotation
            + " (source avatar was " + (ClonedPlayer.IsLocal ? "local" : "remote") + ")");
    }

    /// <summary>
    /// Copy bone localScale from source to clone once, at build time. Nothing animates
    /// bone scale: rigs author it and outfit systems set it on avatar load, so there's no
    /// point paying for a read and a write per bone every frame. Runs after SetHeadscale
    /// so a real head scale on the source still wins, and runs again on every rebuild
    /// (avatar ready, avatar switch, ownership change).
    /// </summary>
    private void ApplyBoneScales()
    {
        int bones = boneCount;
        Transform[] srcBones = sourceBones;
        Transform[] dstBones = cloneBones;
        int[] head = headSubtree;

        for (int i = 0; i < bones; i++)
        {
            Transform src = srcBones[i];
            Transform dst = dstBones[i];
            if (src == null || dst == null)
            {
                continue;
            }

            Vector3 scale = src.localScale;
            if (head[i] != 0 && scale.sqrMagnitude < HiddenScaleSqr)
            {
                // Basis zeroes the head bones so you don't see your own head in first
                // person. Keep whatever scale Instantiate/SetHeadscale gave the clone,
                // otherwise it ends up headless.
                continue;
            }
            dst.localScale = scale;
        }
    }

    private void DestroyClone()
    {
        // Unbind before the clone goes away, so transformSync and blendshapeSync never
        // spend a frame walking transforms that are being destroyed. Keep them around
        // rather than disposing, the next build rebinds them.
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
        cloneRoot = null;
        sourceBones = null;
        cloneBones = null;
        headSubtree = null;
        boneCount = 0;
        silhouetteBones = null;
        silhouetteCount = 0;
        sourceMeshes = null;
        cloneMeshes = null;
        meshCount = 0;
        sourceObjects = null;
        cloneObjects = null;
        lastActive = null;
        sourceRenderers = null;
        cloneRenderers = null;
        lastRendererEnabled = null;
        rendererCount = 0;
    }

    /// <summary>
    /// The sanitizer drops non-whitelisted scripts but leaves the functional components
    /// behind: Animator, colliders, rigidbodies, cloth, audio, lights, particles. A
    /// display-only copy has no business carrying any of that, so keep the transforms and
    /// mesh renderers and destroy the rest.
    ///
    /// Three passes, because Destroy is deferred and RequireComponent chains have to come
    /// apart in a legal order (a joint needs its rigidbody, cloth needs its skinned
    /// renderer). Take the rigidbody out from under a joint and Unity complains.
    /// </summary>
    private void StripCloneComponents(Transform cloneTransform)
    {
        Component[] components = cloneTransform.GetComponentsInChildren<Component>(true);
        int length = components.Length;
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 0; i < length; i++)
            {
                Component c = components[i];
                if (c == null)
                {
                    continue;
                }
                if (c is Transform || c is SkinnedMeshRenderer || c is MeshRenderer || c is MeshFilter)
                {
                    continue;
                }
                bool isCollider = c is Collider;
                bool isRigidbody = c is Rigidbody;
                if (pass == 0 && !isCollider && !isRigidbody)
                {
                    Object.Destroy(c);
                    components[i] = null;
                }
                else if (pass == 1 && isCollider)
                {
                    Object.Destroy(c);
                    components[i] = null;
                }
                else if (pass == 2 && isRigidbody)
                {
                    Object.Destroy(c);
                    components[i] = null;
                }
            }
        }
    }

    /// <summary>
    /// Cache the handful of humanoid bones the grab box gets measured from.
    ///
    /// Spelled out one call at a time instead of looping over a HumanBodyBones[]. Writing
    /// an enum into an array goes through Array.SetValue in the sandbox interpreter, which
    /// won't convert the int to the enum type and throws.
    /// </summary>
    private void CacheSilhouetteBones(Animator cloneAnimator)
    {
        silhouetteBones = null;
        silhouetteCount = 0;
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
    /// own bind offsets, and the animator root is only approximated on remote avatars, which is the
    /// error this exists to cancel (see BuildClone).
    ///
    /// Deliberately yaw only, with world up rather than the spine direction. The copy is meant to
    /// stand up, and any lean the player has is left in the pose where it belongs instead of
    /// tipping the whole copy over.
    /// </summary>
    private bool TryMeasureBodyFacing(Animator animator, out Quaternion facing)
    {
        facing = Quaternion.identity;
        if (animator == null)
        {
            return false;
        }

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

        Vector3 forward = Vector3.Cross(across.normalized, Vector3.up);
        if (forward.sqrMagnitude < FacingEpsilonSqr)
        {
            return false;
        }

        facing = Quaternion.LookRotation(forward.normalized, Vector3.up);
        return true;
    }

    private void SetHeadscale(IBasisPlayer player, Animator clone)
    {
        if (player == null || clone == null)
        {
            return;
        }

        if (player.IsLocal)
        {
            var head = clone.GetBoneTransform(HumanBodyBones.Head);
            if (head != null)
            {
                head.localScale = BasisLocalAvatarDriver.HeadScale;
            }
        }
    }

    private void PairChildren(Transform src, Transform dst, List<Transform> outSrc, List<Transform> outDst)
    {
        int srcCount = src.childCount;
        int dstCount = dst.childCount;
        int count = srcCount < dstCount ? srcCount : dstCount;
        if (srcCount != dstCount)
        {
            Debug.LogWarning("[CozyClone] Hierarchy mismatch under '" + src.name + "' (" + srcCount + " vs " + dstCount + "); pairing what matches.");
        }
        for (int i = 0; i < count; i++)
        {
            Transform s = src.GetChild(i);
            Transform d = dst.GetChild(i);
            outSrc.Add(s);
            outDst.Add(d);
            PairChildren(s, d, outSrc, outDst);
        }
    }

    private void PairSkinnedMeshes(Transform cloneTransform, Transform avatarSource)
    {
        SkinnedMeshRenderer[] src = avatarSource.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        SkinnedMeshRenderer[] dst = cloneTransform.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        int count = src.Length < dst.Length ? src.Length : dst.Length;
        if (src.Length != dst.Length)
        {
            Debug.LogWarning("[CozyClone] Skinned mesh count mismatch (" + src.Length + " vs " + dst.Length + "); pairing what matches.");
        }
        sourceMeshes = src;
        cloneMeshes = dst;
        meshCount = count;
        for (int i = 0; i < count; i++)
        {
            // Flattened bounds confuse culling, and the clone is usually right in front
            // of you anyway, so just skin it every frame.
            dst[i].updateWhenOffscreen = true;
        }
    }

    /// <summary>
    /// Pair up the GameObjects and renderers between source and clone, so outfit toggles
    /// flipped after the build can be pushed across. Instantiate already matched both
    /// states, so the caches start from what the source looks like right now.
    /// </summary>
    private void PairToggleTargets(Transform cloneTransform, Transform avatarSource)
    {
        sourceObjects = new GameObject[boneCount];
        cloneObjects = new GameObject[boneCount];
        lastActive = new int[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            Transform src = sourceBones[i];
            Transform dst = cloneBones[i];
            if (src == null || dst == null)
            {
                continue;
            }
            sourceObjects[i] = src.gameObject;
            cloneObjects[i] = dst.gameObject;
            lastActive[i] = src.gameObject.activeSelf ? 1 : 0;
        }

        MeshRenderer[] srcMesh = avatarSource.GetComponentsInChildren<MeshRenderer>(true);
        MeshRenderer[] dstMesh = cloneTransform.GetComponentsInChildren<MeshRenderer>(true);
        int meshRendererCount = srcMesh.Length < dstMesh.Length ? srcMesh.Length : dstMesh.Length;
        if (srcMesh.Length != dstMesh.Length)
        {
            Debug.LogWarning("[CozyClone] Mesh renderer count mismatch (" + srcMesh.Length + " vs " + dstMesh.Length + "); pairing what matches.");
        }

        rendererCount = meshCount + meshRendererCount;
        sourceRenderers = new Renderer[rendererCount];
        cloneRenderers = new Renderer[rendererCount];
        lastRendererEnabled = new int[rendererCount];
        for (int i = 0; i < meshCount; i++)
        {
            sourceRenderers[i] = sourceMeshes[i];
            cloneRenderers[i] = cloneMeshes[i];
            lastRendererEnabled[i] = sourceMeshes[i].enabled ? 1 : 0;
        }
        for (int i = 0; i < meshRendererCount; i++)
        {
            sourceRenderers[meshCount + i] = srcMesh[i];
            cloneRenderers[meshCount + i] = dstMesh[i];
            lastRendererEnabled[meshCount + i] = srcMesh[i].enabled ? 1 : 0;
        }
    }


    private void OnDestroy()
    {
        torndown = true;
        if (shim != null)
        {
            shim.NetworkMessageReceived -= OnNetworkMessage;
            shim.PlayerJoined -= OnPlayerJoined;
            shim.PlayerLeft -= OnPlayerLeft;
        }
        if (avatarShim != null)
        {
            avatarShim.OnAvatarReady -= OnAvatarReady;
            avatarShim = null;
        }
        if (avatarSwitchWatcher != null)
        {
            avatarSwitchWatcher.Switched -= OnPlayerAvatarSwitched;
            avatarSwitchWatcher.Dispose();
            avatarSwitchWatcher = null;
        }
        switchWatcherPlayer = null;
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
