using Cilbox;
using System.Collections.Generic;
using Basis.Scripts.BasisSdk.Players;
using Basis.Scripts.Drivers;
using Basis.Scripts.Networking;
using UnityEngine;
using BasisNetworkPlayer = Basis.Scripts.Networking.NetworkedAvatar.BasisNetworkPlayer;
using DeliveryMethod = Basis.Network.Core.DeliveryMethod;

/// <summary>
/// Spawns a copy of the owning player's avatar under this prop and keeps it in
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
    [Tooltip("Anchor the avatar copy hangs under. Its rotation lays the copy onto the prop; its scale is driven by this script.")]
    public Transform displayRoot;

    [Header("Display")]

    private const float HiddenScaleSqr = 1e-6f;
    private const float BlendshapeEpsilon = 0.01f;

    private GameObject cloneRoot;

    private Transform[] sourceBones;
    private Transform[] cloneBones;
    private int[] headSubtree;
    private int boneCount;

    private Transform[] silhouetteBones;
    private int silhouetteCount;

    private const int RefitInterval = 4;
    private int refitCountdown;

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

        // Grab the pickup's network component before adding our own shim. Both are
        // BasisNetworkBehaviours and GetComponent only returns the first one.
        shim = Basis.SafeUtil.MakeNetworkable(this);
        if (shim != null)
        {
            shim.NetworkMessageReceived += OnNetworkMessage;
            shim.OwnershipTransfer += OnOwnershipTransfer;
            shim.ServerOwnershipDestroyed += OwnershipDestroyed;
        }

        if (BasisNetworkConnection.LocalPlayerIsConnected)
        {
            if (pickupNet.TryGetIdentifier(out BasisNetworkContentBase.BasisContentInformation information))
            {
                if (BasisNetworkPlayers.TryGetPlayerByUUID(information.UUIDOfCreator, out BasisNetworkPlayer player))
                {
                    if (player.IsLocal)
                    {
                        OwnedPlayer = player.Player;
                        // We spawned it, so claim it and start cloning ourselves.
                        shim.TakeOwnership();
                        HookAvatar();
                    }
                }
            }
        }
        else
        {
            OwnedPlayer = BasisLocalPlayer.Instance;
            shim.TakeOwnership();
            HookAvatar();
        }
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
    /// Someone else grabbed the prop. Whoever owns it is who we clone, so rebuild
    /// against the new owner's avatar.
    /// </summary>
    public void OnOwnershipTransfer(BasisNetworkPlayer NetNewOwner)
    {
        if (NetNewOwner.TryGetPlayer(out OwnedPlayer))
        {
            HookAvatar();
        }
    }

    /// <summary>
    /// Subscribe to the owning player's avatar-ready callback so the clone and its
    /// cached arrays get rebuilt when their avatar loads, instead of polling for it.
    ///
    /// OnAvatarReady is a delegate property rather than a real C# event, which is the
    /// only reason the sandbox can subscribe to it. Assigning it also fires straight
    /// away if the avatar is already loaded, so this drives the first build too.
    /// </summary>
    private void HookAvatar()
    {
        if (OwnedPlayer == null)
        {
            return;
        }

        // Watch for avatar swaps. The OnAvatarReady hook below can't cover this,
        // because its shim lives on the avatar GameObject and that gets destroyed
        // on a swap. This watcher hangs off the player instead, so it survives.
        EnsureSwitchWatcher();

        // The shim has to live on the avatar's GameObject, so there's nothing to hook
        // until the avatar exists. Try the build anyway (it bails safely) and let a
        // later HookAvatar from an ownership transfer pick things up.
        if (OwnedPlayer.BasisAvatar == null || OwnedPlayer.BasisAvatar.Animator == null)
        {
            GenerateClone();
            return;
        }

        GameObject avatarObject = OwnedPlayer.BasisAvatar.Animator.gameObject;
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
    /// Hook the avatar-switch notification for the current OwnedPlayer, once per
    /// player. OnAvatarSwitched on the player is a real C# event, which the sandbox
    /// can't subscribe to, so the shim does it natively and re-exposes it as a
    /// delegate we can add to.
    /// </summary>
    private void EnsureSwitchWatcher()
    {
        if (switchWatcherPlayer == OwnedPlayer)
        {
            return;
        }

        if (avatarSwitchWatcher != null)
        {
            avatarSwitchWatcher.Switched -= OnPlayerAvatarSwitched;
            avatarSwitchWatcher.Dispose();
            avatarSwitchWatcher = null;
        }

        switchWatcherPlayer = OwnedPlayer;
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

    public IBasisPlayer OwnedPlayer;

    /// <summary>
    /// The server dropped the ownership record (the owner left, usually). Nobody to
    /// clone any more, so unhook everything and tear the copy down.
    /// </summary>
    public void OwnershipDestroyed()
    {
        OwnedPlayer = null;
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
    /// The only per-frame work this script does, and on most frames it's a null check and a
    /// decrement. Every RefitInterval frames the grab box gets refitted so it keeps up with
    /// the pose.
    ///
    /// Don't add continuous copying here. Pose belongs in transformSync and face shapes in
    /// blendshapeSync, both of which run natively. Everything in this script goes through
    /// the sandbox interpreter, so a per-frame loop over a full skeleton costs milliseconds
    /// a frame on its own.
    /// </summary>
    private void LateUpdate()
    {
        if (cloneRoot == null)
        {
            return;
        }
        refitCountdown--;
        if (refitCountdown > 0)
        {
            return;
        }
        refitCountdown = RefitInterval;
        FitGrabCollider();
    }

    private void BuildClone()
    {
        // OwnedPlayer isn't set until ownership resolves, and on the offline/spawn path
        // their avatar may still be loading. Nothing to clone yet either way.
        if (OwnedPlayer == null || OwnedPlayer.BasisAvatar == null || OwnedPlayer.BasisAvatar.Animator == null)
        {
            Debug.LogWarning("[CozyClone] No owned player/avatar yet; deferring clone build.");
            return;
        }

        var sourceRoot = OwnedPlayer.BasisAvatar.Animator.gameObject;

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
        cloneTransform.localRotation = Quaternion.identity;
        cloneTransform.localScale = sourceRoot.transform.localScale;

        List<Transform> src = new List<Transform>();
        List<Transform> dst = new List<Transform>();
        PairChildren(sourceRoot.transform, cloneTransform, src, dst);
        sourceBones = src.ToArray();
        cloneBones = dst.ToArray();
        boneCount = sourceBones.Length;

        headSubtree = new int[boneCount];
        Animator sourceAnimator = OwnedPlayer.BasisAvatar.Animator;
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

        SetHeadscale(OwnedPlayer, cloneRoot.GetComponent<Animator>());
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
