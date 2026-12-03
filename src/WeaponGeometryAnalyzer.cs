using System;
using System.Collections.Generic;
using UnityEngine;

namespace MWDoF
{
    public struct OpticInspectionEntry
    {
        public string GameObjectName;
        public string MaterialName;
        public string ShaderName;
        public int OriginalQueue;
        public int ActiveQueue;
        public int PassCount;
        public bool HasRenderTexture;
        public OpticMaterialKind Kind;
    }

    /// <summary>
    /// Runtime weapon geometry & optic classifier informed by our offline analysis of real
    /// Ravenfield Workshop weapon bundles (MW19 M4/AK105, AK-12 Kilav, Glock 43X, 1911, Kar98k, SMGs, Shotguns).
    ///
    /// Key insights applied directly:
    /// 1) Parallax holographic sights use HUD/Portal + HUD/Additive / HUD/Light (QUEUE=Transparent) or Simon Mercuzot/RedDot.
    /// 2) 3D PiP scopes commonly use Simon Mercuzot/Scope (QUEUE=Transparent or customRQ=0), Custom/ParallaxScope (_RenderTexture),
    ///    or Custom/LeMParallaxScope — detected generically via RenderTexture property inspection and promoted to RQ=2550 if <= 2500.
    /// 3) Opaque/cutout dedicated reticles (RQ <= 2500) are promoted to RQ=2550 so Unity renders all shader passes natively after ViewModel DoF.
    /// </summary>
    public sealed class WeaponGeometryAnalyzer
    {
        private static readonly string[] FallbackTextureProperties =
        {
            "_MainTex", "_ZoomTex", "_ScopeTex", "_RenderTex", "_RenderTexture", "_BaseMap", "_RedDotTex", "_Reticle", "_ReticleTex"
        };

        private Weapon _cachedWeapon;
        private int _cachedSightModeIndex = -999;
        private float _nextRefreshTime;

        private Camera[] _weaponCameras;
        private readonly List<Renderer> _opaqueGunRenderers = new List<Renderer>(32);
        private readonly List<Material> _opaqueOpticMaterials = new List<Material>(8);
        private readonly List<OpticInspectionEntry> _inspectionEntries = new List<OpticInspectionEntry>(32);
        private readonly Dictionary<Material, int> _bodyMaterialUseCounts = new Dictionary<Material, int>(32);

        public bool HasHoloOrRedDotOptic { get; private set; }
        public string ActiveSightModeName { get; private set; } = string.Empty;
        public List<Material> OpaqueOpticMaterials => _opaqueOpticMaterials;
        public List<OpticInspectionEntry> InspectionEntries => _inspectionEntries;

        public void Reset()
        {
            _cachedWeapon = null;
            _cachedSightModeIndex = -999;
            _weaponCameras = null;
            _opaqueGunRenderers.Clear();
            _opaqueOpticMaterials.Clear();
            _inspectionEntries.Clear();
            _bodyMaterialUseCounts.Clear();
            HasHoloOrRedDotOptic = false;
            ActiveSightModeName = string.Empty;
        }

        public void InspectWeapon(Weapon weapon, int activeSightModeIndex, Func<Material, int> originalQueueLookup = null)
        {
            if (weapon == null)
            {
                if (_cachedWeapon != null) Reset();
                return;
            }

            if (_cachedWeapon == weapon && _cachedSightModeIndex == activeSightModeIndex && Time.unscaledTime < _nextRefreshTime)
            {
                return;
            }

            _cachedWeapon = weapon;
            _cachedSightModeIndex = activeSightModeIndex;
            _nextRefreshTime = Time.unscaledTime + 0.5f;

            _opaqueGunRenderers.Clear();
            _opaqueOpticMaterials.Clear();
            _inspectionEntries.Clear();
            _bodyMaterialUseCounts.Clear();
            HasHoloOrRedDotOptic = false;
            ActiveSightModeName = ResolveSightModeName(weapon, activeSightModeIndex);

            _weaponCameras = weapon.GetComponentsInChildren<Camera>(true);

            // Pass 1: count non-optic body material usage so generic metal/body materials are never promoted
            CountBodyMaterialUsage(weapon.transform, weapon, originalQueueLookup);
            if (weapon.parentWeapon != null && weapon.parentWeapon != weapon)
            {
                CountBodyMaterialUsage(weapon.parentWeapon.transform, weapon.parentWeapon, originalQueueLookup);
            }

            // Pass 2: classify materials, collect opaque optics to promote (<=2500 -> 2550), and record diagnostics
            CollectRenderers(weapon.transform, weapon, originalQueueLookup);
            if (weapon.parentWeapon != null && weapon.parentWeapon != weapon)
            {
                CollectRenderers(weapon.parentWeapon.transform, weapon.parentWeapon, originalQueueLookup);
            }

            // SightMode name hints (e.g. "Holo", "Red Dot", "EOTech", "1P87", "Reflex", "Canted")
            if (!HasHoloOrRedDotOptic && !string.IsNullOrEmpty(ActiveSightModeName))
            {
                string sn = ActiveSightModeName.ToLowerInvariant();
                if (sn.Contains("holo") || sn.Contains("dot") || sn.Contains("reflex") ||
                    sn.Contains("eotech") || sn.Contains("rmr") || sn.Contains("1p87") || sn.Contains("aimpoint"))
                {
                    HasHoloOrRedDotOptic = true;
                }
            }
        }

        private void CountBodyMaterialUsage(Transform root, Weapon weapon, Func<Material, int> originalQueueLookup)
        {
            if (root == null) return;
            Renderer[] found = root.GetComponentsInChildren<Renderer>(true);
            SkinnedMeshRenderer arms = weapon != null ? weapon.arms : null;
            RenderTexture primaryPipRt = (weapon != null && weapon.renderTextureCamera != null) ? weapon.renderTextureCamera.targetTexture : null;

            for (int i = 0; i < found.Length; i++)
            {
                Renderer r = found[i];
                if (r == null || r == arms) continue;
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;

                Material[] mats = r.sharedMaterials;
                if (mats == null) continue;

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;

                    int origRq = originalQueueLookup != null ? originalQueueLookup(mat) : mat.renderQueue;
                    if (origRq >= 2400) continue;

                    string shName = mat.shader != null ? mat.shader.name : string.Empty;
                    string mName = mat.name ?? string.Empty;
                    if (OpticShaderClassifier.IsDedicatedOpticShader(shName) ||
                        OpticShaderClassifier.IsDedicatedReticleOrLensMaterialName(mName))
                    {
                        continue;
                    }

                    InspectMaterialTextures(mat, primaryPipRt, out bool hasRt, out _);
                    if (hasRt) continue;

                    _bodyMaterialUseCounts.TryGetValue(mat, out int cnt);
                    _bodyMaterialUseCounts[mat] = cnt + 1;
                }
            }
        }

        private void CollectRenderers(Transform root, Weapon weapon, Func<Material, int> originalQueueLookup)
        {
            if (root == null) return;
            Renderer[] found = root.GetComponentsInChildren<Renderer>(true);
            SkinnedMeshRenderer arms = weapon != null ? weapon.arms : null;
            RenderTexture primaryPipRt = (weapon != null && weapon.renderTextureCamera != null) ? weapon.renderTextureCamera.targetTexture : null;

            for (int i = 0; i < found.Length; i++)
            {
                Renderer r = found[i];
                if (r == null) continue;
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;

                Material[] mats = r.sharedMaterials;
                if (mats == null || mats.Length == 0) continue;

                bool isArms = (r == arms);
                bool hasOpaqueNonOptic = false;

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;

                    int activeRq = mat.renderQueue;
                    int origRq = originalQueueLookup != null ? originalQueueLookup(mat) : activeRq;
                    string shName = mat.shader != null ? mat.shader.name : string.Empty;
                    string mName = mat.name ?? string.Empty;
                    string goName = r.gameObject != null ? r.gameObject.name : string.Empty;

                    InspectMaterialTextures(mat, primaryPipRt, out bool hasRenderTex, out bool hasRedDotTexProp);

                    if (!HasHoloOrRedDotOptic && r.enabled && r.gameObject.activeInHierarchy)
                    {
                        if (OpticShaderClassifier.IsHoloOrRedDotMaterial(shName, mName, hasRedDotTexProp))
                        {
                            HasHoloOrRedDotOptic = true;
                        }
                    }

                    bool isBodyShared = _bodyMaterialUseCounts.TryGetValue(mat, out int bodyCount) && bodyCount >= 2;
                    OpticMaterialKind kind = OpticShaderClassifier.ClassifyMaterial(
                        shName, mName, goName, origRq, hasRenderTex, isBodyShared, isArms);

                    if (OpticShaderClassifier.ShouldPromote(kind))
                    {
                        if (!_opaqueOpticMaterials.Contains(mat))
                        {
                            _opaqueOpticMaterials.Add(mat);
                        }
                    }
                    else if (origRq <= 2500)
                    {
                        hasOpaqueNonOptic = true;
                    }

                    if (_inspectionEntries.Count < 64 &&
                        (kind != OpticMaterialKind.OpaqueGunBody || hasRenderTex || hasRedDotTexProp || origRq > 2400))
                    {
                        _inspectionEntries.Add(new OpticInspectionEntry
                        {
                            GameObjectName = goName,
                            MaterialName = mName,
                            ShaderName = shName,
                            OriginalQueue = origRq,
                            ActiveQueue = activeRq,
                            PassCount = mat.passCount,
                            HasRenderTexture = hasRenderTex,
                            Kind = kind
                        });
                    }
                }

                if (hasOpaqueNonOptic && !_opaqueGunRenderers.Contains(r))
                {
                    _opaqueGunRenderers.Add(r);
                }
            }
        }

        private void InspectMaterialTextures(
            Material mat,
            RenderTexture primaryPipRt,
            out bool hasRenderTexture,
            out bool hasRedDotTexProp)
        {
            hasRenderTexture = false;
            hasRedDotTexProp = false;

            string[] propNames;
            try
            {
                propNames = mat.GetTexturePropertyNames();
            }
            catch
            {
                propNames = FallbackTextureProperties;
            }

            if (propNames == null) return;

            for (int p = 0; p < propNames.Length; p++)
            {
                string prop = propNames[p];
                if (string.IsNullOrEmpty(prop)) continue;
                if (string.Equals(prop, "_RedDotTex", StringComparison.OrdinalIgnoreCase))
                {
                    hasRedDotTexProp = true;
                }

                if (hasRenderTexture) continue;
                if (!mat.HasProperty(prop)) continue;

                Texture tex = mat.GetTexture(prop);
                if (tex == null) continue;

                if (tex is RenderTexture || (primaryPipRt != null && tex == primaryPipRt))
                {
                    hasRenderTexture = true;
                    continue;
                }

                if (_weaponCameras != null)
                {
                    for (int c = 0; c < _weaponCameras.Length; c++)
                    {
                        Camera cam = _weaponCameras[c];
                        if (cam != null && cam.targetTexture != null && tex == cam.targetTexture)
                        {
                            hasRenderTexture = true;
                            break;
                        }
                    }
                }
            }
        }

        private static string ResolveSightModeName(Weapon weapon, int activeIdx)
        {
            try
            {
                if (weapon.configuration != null &&
                    weapon.configuration.sightModes != null &&
                    activeIdx >= 0 &&
                    activeIdx < weapon.configuration.sightModes.Length)
                {
                    return weapon.configuration.sightModes[activeIdx].name ?? string.Empty;
                }
            }
            catch { }
            return string.Empty;
        }

        public bool HasAlignedActivePipCamera(Weapon weapon, Camera referenceCam)
        {
            if (weapon == null) return false;

            if (IsAlignedActivePipCamera(weapon.renderTextureCamera, referenceCam, requireRenderTexture: false))
            {
                return true;
            }

            if (_weaponCameras != null)
            {
                for (int i = 0; i < _weaponCameras.Length; i++)
                {
                    if (IsAlignedActivePipCamera(_weaponCameras[i], referenceCam, requireRenderTexture: true))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsAlignedActivePipCamera(Camera pipCam, Camera referenceCam, bool requireRenderTexture)
        {
            if (pipCam == null || !pipCam.enabled || !pipCam.gameObject.activeInHierarchy)
            {
                return false;
            }
            if (requireRenderTexture && pipCam.targetTexture == null)
            {
                return false;
            }
            if (referenceCam == null)
            {
                return true;
            }

            Transform refTf = referenceCam.transform;
            Vector3 pipPos = pipCam.transform.position;
            Vector3 localPos = refTf.InverseTransformPoint(pipPos);
            float forwardDot = Vector3.Dot(pipCam.transform.forward, refTf.forward);
            Vector3 vp = referenceCam.WorldToViewportPoint(pipPos);

            return OpticalModel.IsPipCameraAligned(localPos.x, localPos.y, localPos.z, forwardDot, vp.x, vp.y);
        }

        /// <summary>
        /// Fallback CPU Z-bounds estimate used strictly for frame 1 before CS_VmDepthStats GPU
        /// depth histogram arrives. Filters out arms and far-projected parallax reticle meshes (>1.6m).
        /// </summary>
        public void EstimateCpuFallbackBounds(Camera vmCam, Weapon weapon, out float minZ, out float maxZ)
        {
            minZ = 0.14f;
            maxZ = 0.72f;
            if (vmCam == null || weapon == null || _opaqueGunRenderers.Count == 0)
            {
                return;
            }

            Transform camTf = vmCam.transform;
            SkinnedMeshRenderer armsA = weapon.arms;
            SkinnedMeshRenderer armsB = weapon.parentWeapon != null ? weapon.parentWeapon.arms : null;

            float foundMin = float.MaxValue;
            float foundMax = 0f;
            bool found = false;

            for (int i = 0; i < _opaqueGunRenderers.Count; i++)
            {
                Renderer r = _opaqueGunRenderers[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (r == armsA || r == armsB) continue;

                Bounds b = r.bounds;
                Vector3 c = b.center;
                Vector3 e = b.extents;
                if (e.sqrMagnitude < 1e-6f) continue;

                for (int sx = -1; sx <= 1; sx += 2)
                {
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 corner = new Vector3(c.x + sx * e.x, c.y + sy * e.y, c.z + sz * e.z);
                            float z = camTf.InverseTransformPoint(corner).z;
                            // Ignore behind-eye stock vertices and far-projected parallax reticles (>1.55m)
                            if (z > 0.04f && z < 1.55f)
                            {
                                if (z < foundMin) foundMin = z;
                                if (z > foundMax) foundMax = z;
                                found = true;
                            }
                        }
                    }
                }
            }

            if (found && foundMax > foundMin + 0.08f)
            {
                minZ = foundMin;
                maxZ = foundMax;
            }
        }
    }
}
