using System;
using System.Collections.Generic;
using UnityEngine;

namespace MWDoF
{
    /// <summary>
    /// Runtime weapon geometry & optic classifier informed by our offline analysis of real
    /// Ravenfield Workshop weapon bundles (MW19 M4/AK105, AK-12 Kilav, Glock 43X, 1911, Kar98k, SMGs, Shotguns).
    ///
    /// Key insights applied directly:
    /// 1) Parallax holographic sights use HUD/Portal + HUD/Additive / HUD/Light (QUEUE=Transparent) at Z=4..7m.
    /// 2) 3D PiP scopes commonly use Simon Mercuzot/Scope (QUEUE=Transparent, property _ZoomTex), while rare mods
    ///    use opaque RenderTexture lenses — we detect BOTH and exclude any opaque PiP lens during the Opaque pass.
    /// 3) Weapon.sightModes[activeSightModeIndex] and coaxial camera alignment distinguish active scopes from
    ///    folded magnifiers or canted backup sights.
    /// </summary>
    public sealed class WeaponGeometryAnalyzer
    {
        private static readonly string[] PipTextureProperties =
        {
            "_MainTex", "_ZoomTex", "_ScopeTex", "_RenderTex", "_BaseMap"
        };

        private Weapon _cachedWeapon;
        private int _cachedSightModeIndex = -999;
        private float _nextRefreshTime;

        private Camera[] _weaponCameras;
        private readonly List<Renderer> _opaqueGunRenderers = new List<Renderer>(32);
        private readonly List<Renderer> _opaquePipLensRenderers = new List<Renderer>(4);

        public bool HasHoloOrRedDotOptic { get; private set; }
        public string ActiveSightModeName { get; private set; } = string.Empty;
        public List<Renderer> OpaquePipLensRenderers => _opaquePipLensRenderers;

        public void Reset()
        {
            _cachedWeapon = null;
            _cachedSightModeIndex = -999;
            _weaponCameras = null;
            _opaqueGunRenderers.Clear();
            _opaquePipLensRenderers.Clear();
            HasHoloOrRedDotOptic = false;
            ActiveSightModeName = string.Empty;
        }

        public void InspectWeapon(Weapon weapon, int activeSightModeIndex)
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
            _opaquePipLensRenderers.Clear();
            HasHoloOrRedDotOptic = false;
            ActiveSightModeName = ResolveSightModeName(weapon, activeSightModeIndex);

            _weaponCameras = weapon.GetComponentsInChildren<Camera>(true);

            CollectRenderers(weapon.transform, weapon);
            if (weapon.parentWeapon != null && weapon.parentWeapon != weapon)
            {
                CollectRenderers(weapon.parentWeapon.transform, weapon.parentWeapon);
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

        private void CollectRenderers(Transform root, Weapon weapon)
        {
            if (root == null) return;
            Renderer[] found = root.GetComponentsInChildren<Renderer>(true);
            RenderTexture primaryPipRt = (weapon.renderTextureCamera != null) ? weapon.renderTextureCamera.targetTexture : null;

            for (int i = 0; i < found.Length; i++)
            {
                Renderer r = found[i];
                if (r == null) continue;
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;

                Material[] mats = r.sharedMaterials;
                if (mats == null || mats.Length == 0) continue;

                bool hasOpaque = false;
                bool isOpaquePipLens = false;

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;

                    int rq = mat.renderQueue;
                    string shName = mat.shader != null ? mat.shader.name : string.Empty;
                    string mName = mat.name ?? string.Empty;

                    // Detect HUD/Portal, HUD/Additive, HUD/Light, or reticle shaders (from real MW19/Kilav bundle audit)
                    if (!HasHoloOrRedDotOptic && r.enabled && r.gameObject.activeInHierarchy)
                    {
                        if (IsHoloOrReticleMaterial(shName, mName))
                        {
                            HasHoloOrRedDotOptic = true;
                        }
                    }

                    // Check if material displays a PiP RenderTexture via _MainTex OR _ZoomTex (Simon Mercuzot/Scope)
                    if (rq < 2500)
                    {
                        hasOpaque = true;
                        if (UsesAnyPipRenderTexture(mat, primaryPipRt))
                        {
                            isOpaquePipLens = true;
                        }
                    }
                }

                if (isOpaquePipLens)
                {
                    if (!_opaquePipLensRenderers.Contains(r))
                    {
                        _opaquePipLensRenderers.Add(r);
                    }
                }
                else if (hasOpaque)
                {
                    if (!_opaqueGunRenderers.Contains(r))
                    {
                        _opaqueGunRenderers.Add(r);
                    }
                }
            }
        }

        private bool UsesAnyPipRenderTexture(Material mat, RenderTexture primaryPipRt)
        {
            for (int p = 0; p < PipTextureProperties.Length; p++)
            {
                string prop = PipTextureProperties[p];
                if (!mat.HasProperty(prop)) continue;
                Texture tex = mat.GetTexture(prop);
                if (tex == null) continue;

                if (primaryPipRt != null && tex == primaryPipRt) return true;

                if (_weaponCameras != null)
                {
                    for (int c = 0; c < _weaponCameras.Length; c++)
                    {
                        Camera cam = _weaponCameras[c];
                        if (cam != null && cam.targetTexture != null && tex == cam.targetTexture)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool IsHoloOrReticleMaterial(string shaderName, string matName)
        {
            if (!string.IsNullOrEmpty(shaderName))
            {
                if (shaderName.IndexOf("HUD/Portal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shaderName.IndexOf("HUD/Additive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shaderName.IndexOf("HUD/Light", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shaderName.IndexOf("Reticle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shaderName.IndexOf("Holo", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(matName))
            {
                if (matName.IndexOf("reticle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    matName.IndexOf("holo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    matName.IndexOf("reddot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    matName.IndexOf("hud glass", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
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
