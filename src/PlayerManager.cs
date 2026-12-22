using System;
using System.Collections;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;
using UnityStandardAssets.Characters.FirstPerson;

namespace YggBpQuickSave
{
    /// <summary>
    /// Captures and safely restores player position, yaw, camera pitch, GridManager state,
    /// terrain/underground _CULLABLE + Addressables EnvironmentPart streaming, and grounded footing.
    /// </summary>
    public static class PlayerManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static PlayerSnapshot Capture()
        {
            var snap = new PlayerSnapshot();
            var playerGo = SceneCache.PlayerGo;
            if (playerGo != null)
            {
                snap.Position = new Vec3Dto(playerGo.transform.position);
                snap.RotationY = playerGo.transform.eulerAngles.y;

                var camTf = playerGo.transform.Find("FirstPersonCharacter");
                if (camTf != null)
                    snap.CameraPitchX = camTf.localEulerAngles.x;

                var fpc = playerGo.GetComponent<FirstPersonController>();
                if (fpc != null)
                    snap.EnableYCheck = fpc.EnableYCheck;

                // Record exact floor collider's cullable/zone ancestor chain so underground lazy zones
                // (including vanilla typos like 'cullabe - PRECiPICE', '_CULLBLE - mine joint', and Sigil '_CULL')
                // stream back cleanly before the downward floor raycast.
                if (TryFindFloorBelow(playerGo.transform.position, out RaycastHit hit) && hit.collider != null)
                {
                    Transform cur = hit.collider.transform;
                    int guard = 0;
                    while (cur != null && guard < 16)
                    {
                        string n = cur.name ?? string.Empty;
                        if (n.IndexOf("cull", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (cur.parent != null && cur.parent.name == "UNDERGROUND"))
                        {
                            string p = SceneCache.GetCanonicalPath(cur);
                            if (!string.IsNullOrEmpty(p) && !snap.ActiveUndergroundZones.Contains(p))
                                snap.ActiveUndergroundZones.Add(p);
                        }
                        cur = cur.parent;
                        guard++;
                    }
                }
            }

            var gm = GridManager.Instance;
            if (gm != null)
            {
                snap.GridState = (int)gm.CurrentState;
                if (gm.LastRoom != null)
                    snap.LastRoomName = gm.LastRoom.name ?? string.Empty;
            }

            var terrain = SceneCache.TerrainRoot;
            if (terrain != null)
                snap.TerrainActive = terrain.activeSelf;

            // Also record any currently active cullable containers under /UNDERGROUND/* (up to depth 5
            // so nested zones like Candle Room/_CULLABLE - candle room/_STATIC/cullabe - PRECiPICE and
            // Inner Sanctum/.../SIGIL ROOM - */_CULL are always restored even if player jumped mid-air).
            var ug = SceneCache.UndergroundRoot;
            if (ug != null && snap.Position.Y < -2.0f)
            {
                for (int i = 0; i < ug.transform.childCount; i++)
                {
                    var zone = ug.transform.GetChild(i);
                    if (zone == null || !zone.gameObject.activeInHierarchy) continue;
                    CollectActiveUndergroundCulls(zone, depth: 0, maxDepth: 5, snap.ActiveUndergroundZones);
                }
            }

            return snap;
        }

        private static void CollectActiveUndergroundCulls(Transform cur, int depth, int maxDepth, List<string> outZones)
        {
            if (cur == null || depth > maxDepth || !cur.gameObject.activeInHierarchy) return;
            for (int i = 0; i < cur.childCount; i++)
            {
                var ch = cur.GetChild(i);
                if (ch == null || !ch.gameObject.activeInHierarchy) continue;
                string n = ch.name ?? string.Empty;
                // Match _CULLABLE, _CULLBLE, cullabe, _CULL containers while skipping trigger boxes like "Cull - ..."
                if (n.IndexOf("cull", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !n.StartsWith("Cull -", StringComparison.OrdinalIgnoreCase) &&
                    n.IndexOf("collider", StringComparison.OrdinalIgnoreCase) < 0 &&
                    n.IndexOf("cullider", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string p = SceneCache.GetCanonicalPath(ch);
                    if (!string.IsNullOrEmpty(p) && !outZones.Contains(p))
                        outZones.Add(p);
                }
                if (depth < maxDepth)
                    CollectActiveUndergroundCulls(ch, depth + 1, maxDepth, outZones);
            }
        }

        public static IEnumerator RestoreCoroutine(
            PlayerSnapshot snap,
            WorldStreamingSnapshot streamingSnap,
            List<EnvironmentPart> preloadedParts,
            int savedSteps)
        {
            if (snap == null || snap.Position == null) yield break;

            var playerGo = SceneCache.PlayerGo;
            if (playerGo == null)
            {
                Logger.Warning("[Player] FPSController - Prince not found.");
                yield break;
            }

            var fpc = playerGo.GetComponent<FirstPersonController>();
            var cc = playerGo.GetComponent<CharacterController>();

            // 1. Freeze controller & CC before moving so gravity/RoomVerticalCheck cannot interfere
            if (fpc != null)
            {
                fpc.EnableYCheck = false;
                fpc.enabled = false;
            }
            if (cc != null) cc.enabled = false;

            // 2. Restore GridManager state & /TERRAIN visibility
            var gm = GridManager.Instance;
            if (gm != null)
            {
                try
                {
                    var desired = (GridState)snap.GridState;
                    gm.CurrentState = desired;
                    if (desired == GridState.ALL_OFF)
                        gm.DisableRoomColliders();
                    else
                        gm.EnableRoomColliders();
                }
                catch { }
            }

            var terrain = SceneCache.TerrainRoot;
            if (terrain != null && terrain.activeSelf != snap.TerrainActive)
                terrain.SetActive(snap.TerrainActive);

            // 3. Gather all Addressables EnvironmentParts to await (scene-wide WorldStreaming + legacy ActiveUndergroundZones)
            var loadingParts = new List<EnvironmentPart>();
            var seenParts = new HashSet<IntPtr>();
            if (preloadedParts != null)
            {
                for (int i = 0; i < preloadedParts.Count; i++)
                {
                    var ep = preloadedParts[i];
                    if (ep != null && seenParts.Add(ep.Pointer))
                        loadingParts.Add(ep);
                }
            }

            // Legacy fallback only when loading older saves without a WorldStreaming visibility snapshot
            bool hasModernVisibility = streamingSnap != null &&
                streamingSnap.VisibilityDiffsByRoot != null &&
                streamingSnap.VisibilityDiffsByRoot.Count > 0;
            if (!hasModernVisibility && snap.ActiveUndergroundZones != null && snap.ActiveUndergroundZones.Count > 0)
            {
                for (int i = 0; i < snap.ActiveUndergroundZones.Count; i++)
                {
                    string raw = snap.ActiveUndergroundZones[i];
                    GameObject go = raw.StartsWith("/")
                        ? SceneCache.FindByPath(raw, useCache: false)
                        : SceneCache.FindByPath("/UNDERGROUND/" + raw, useCache: false);
                    if (go == null) continue;

                    ActivateWithParents(go.transform);
                    var ep = TriggerEnvironmentPartLoad(go.transform);
                    if (ep != null && seenParts.Add(ep.Pointer)) loadingParts.Add(ep);
                    if (go.transform.parent != null)
                    {
                        var pep = TriggerEnvironmentPartLoad(go.transform.parent);
                        if (pep != null && seenParts.Add(pep.Pointer)) loadingParts.Add(pep);
                    }
                }
            }

            // 4. Move player to saved coordinates + wait for EnvironmentParts & downward floor collider raycast
            Vector3 targetPos = snap.Position.ToVector3();
            playerGo.transform.position = targetPos + Vector3.up * 0.15f;
            playerGo.transform.rotation = Quaternion.Euler(0f, snap.RotationY, 0f);

            var camTf = playerGo.transform.Find("FirstPersonCharacter");
            if (camTf != null)
                camTf.localEulerAngles = new Vector3(snap.CameraPitchX, 0f, 0f);

            float deadline = Time.unscaledTime + 6.0f;
            RaycastHit floorHit = default;
            bool hitFloor = false;
            while (Time.unscaledTime < deadline)
            {
                bool allSet = true;
                for (int i = 0; i < loadingParts.Count; i++)
                {
                    var ep = loadingParts[i];
                    if (ep != null && ep.gameObject != null && ep.gameObject.activeInHierarchy && !ep.IsSet)
                    {
                        allSet = false;
                        break;
                    }
                }

                if (TryFindFloorBelow(targetPos, out floorHit))
                {
                    hitFloor = true;
                    if (allSet) break;
                }
                yield return null;
            }

            if (hitFloor && cc != null)
            {
                float halfH = cc.height * 0.5f;
                float floorSafeY = floorHit.point.y + halfH + cc.skinWidth + 0.03f;
                // Guard against any non-floor prop collider slightly above targetPos
                float safeY = (floorSafeY - targetPos.y > 0.6f) ? targetPos.y : Mathf.Max(targetPos.y, floorSafeY);
                playerGo.transform.position = new Vector3(targetPos.x, safeY, targetPos.z);
            }
            else
            {
                playerGo.transform.position = targetPos;
            }

            // Sync newly activated Phase 3 colliders & player transform into PhysX and absorb any
            // Phase 3 frame-time spike across one frozen frame before enabling CharacterController/FPC.
            Physics.SyncTransforms();
            yield return null;

            if (cc != null) cc.enabled = true;
            if (fpc != null)
            {
                fpc.m_MoveDir = Vector3.zero;
                fpc.EnableYCheck = snap.EnableYCheck;
                if (camTf != null && fpc.m_MouseLook != null)
                {
                    try { fpc.m_MouseLook.Init(playerGo.transform, camTf); } catch { }
                }
                fpc.enabled = true;
            }

            // Wait 3 frames so GridManager.Update sees the restored position and any post-warp
            // room-entry collider trigger settles, then finalize Cullers/ExteriorMask & exact Steps.
            yield return null;
            yield return null;
            WorldStreamingManager.FinishPostWarpRestore(streamingSnap);
            yield return null;
            FsmHelper.SetFsmInt("/__SYSTEM/HUD/Steps", "STEPS", savedSteps, new[] { "Update" });

            Logger.Msg($"[Player] Restored to {playerGo.transform.position} (yaw={snap.RotationY:F1}, pitch={snap.CameraPitchX:F1}, floorHit={hitFloor}, envParts={loadingParts.Count}).");
        }

        private static bool TryFindFloorBelow(Vector3 playerPos, out RaycastHit bestHit)
        {
            bestHit = default;
            var hits = Physics.RaycastAll(playerPos + Vector3.up * 0.45f, Vector3.down, 6.0f, ~0, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return false;

            Transform playerTf = SceneCache.PlayerGo != null ? SceneCache.PlayerGo.transform : null;
            float maxAllowedY = playerPos.y + 0.15f;
            float highestY = float.NegativeInfinity;
            bool found = false;
            for (int i = 0; i < hits.Length; i++)
            {
                var h = hits[i];
                if (h.collider == null || h.collider.isTrigger) continue;
                if (playerTf != null && h.collider.transform.IsChildOf(playerTf)) continue;
                if (h.point.y > maxAllowedY) continue;
                if (h.point.y > highestY)
                {
                    highestY = h.point.y;
                    bestHit = h;
                    found = true;
                }
            }
            return found;
        }

        private static void ActivateWithParents(Transform t)
        {
            Transform cur = t;
            while (cur != null)
            {
                if (!cur.gameObject.activeSelf) cur.gameObject.SetActive(true);
                cur = cur.parent;
            }
        }

        private static EnvironmentPart TriggerEnvironmentPartLoad(Transform root)
        {
            if (root == null) return null;
            try
            {
                var envPart = root.GetComponent<EnvironmentPart>() ?? root.GetComponentInChildren<EnvironmentPart>(true);
                if (envPart == null) return null;
                if (!envPart.IsSet && !envPart.IsLoading)
                {
                    var mgr = AddressablesManager.Instance;
                    if (mgr != null) mgr.SetEnvironmentMeshes(envPart);
                    else envPart.SetEnvironmentMeshes();
                }
                return envPart;
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Player] TriggerEnvironmentPartLoad('{root.name}') error: {ex.Message}");
                return null;
            }
        }
    }
}
