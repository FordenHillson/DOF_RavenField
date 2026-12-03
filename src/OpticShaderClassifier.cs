using System;

namespace MWDoF
{
    public enum OpticMaterialKind
    {
        OpaqueGunBody = 0,
        NativeTransparent = 1,
        PromotedOpaquePipLens = 2,
        PromotedOpaqueOpticShader = 3,
        PromotedOpaqueReticle = 4
    }

    /// <summary>
    /// Pure classification rules for Ravenfield Workshop optic/reticle/lens shaders and materials.
    /// Shared directly with MWDoF.Tests without Unity runtime dependencies.
    /// </summary>
    public static class OpticShaderClassifier
    {
        public const int PromotedOpticRenderQueue = 2550;

        private static readonly string[] HoloReticleShaderTokens =
        {
            "HUD/Portal",
            "HUD/Additive",
            "HUD/Light",
            "HUD/Standard",
            "Simon Mercuzot/RedDot",
            "Custom/Magnification",
            "Reticle",
            "Holo",
            "RedDot",
            "Collimat"
        };

        private static readonly string[] HoloReticleMatTokens =
        {
            "reticle",
            "holo",
            "reddot",
            "red dot",
            "hud glass",
            "hud_glass",
            "eotech",
            "rmr",
            "reflex"
        };

        private static readonly string[] DedicatedOpticShaderTokens =
        {
            "ParallaxScope",
            "LeMParallaxScope",
            "Scope",
            "Reticle",
            "RedDot",
            "Holo",
            "Optic",
            "Collimat",
            "Magnif",
            "Crosshair",
            "Portal",
            "Thermal"
        };

        private static readonly string[] DedicatedReticleMatTokens =
        {
            "reticle",
            "reddot",
            "red dot",
            "crosshair",
            "holo",
            "hud_red",
            "hud glass",
            "hud_glass",
            "scopelens",
            "scope_lens",
            "scope glass",
            "scope_glass",
            "acogrec",
            "dot_sight",
            "tritium",
            "fluorescen",
            "illuminated",
            "sight_glass",
            "sightglass"
        };

        private static readonly string[] CutoutOpticContextTokens =
        {
            "scope",
            "sight",
            "optic",
            "lens",
            "reticle",
            "acog",
            "holo",
            "dot",
            "glass",
            "crosshair"
        };

        private static readonly string[] UnlitTextureReticleTokens =
        {
            "scope",
            "reticle",
            "sight",
            "crosshair",
            "dot",
            "optic",
            "lens",
            "acog",
            "holo",
            "hud"
        };

        private static readonly string[] UnlitColorReticleTokens =
        {
            "reticle",
            "dot",
            "crosshair",
            "hud_red",
            "holo",
            "tritium",
            "laser"
        };

        public static bool IsHoloOrRedDotMaterial(string shaderName, string matName, bool hasRedDotTexProp = false)
        {
            if (hasRedDotTexProp)
            {
                return true;
            }

            if (ContainsAny(shaderName, HoloReticleShaderTokens))
            {
                return true;
            }

            return ContainsAny(matName, HoloReticleMatTokens);
        }

        public static bool IsDedicatedOpticShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName))
            {
                return false;
            }

            if (shaderName.StartsWith("HUD/", StringComparison.OrdinalIgnoreCase) ||
                shaderName.StartsWith("Simon Mercuzot/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return ContainsAny(shaderName, DedicatedOpticShaderTokens);
        }

        public static bool IsDedicatedReticleOrLensMaterialName(string matName)
        {
            return ContainsAny(matName, DedicatedReticleMatTokens);
        }

        public static OpticMaterialKind ClassifyMaterial(
            string shaderName,
            string matName,
            string goName,
            int renderQueue,
            bool hasRenderTexture,
            bool isBodySharedMaterial,
            bool isArmsRenderer)
        {
            if (renderQueue > 2500)
            {
                return OpticMaterialKind.NativeTransparent;
            }

            if (isArmsRenderer)
            {
                return OpticMaterialKind.OpaqueGunBody;
            }

            if (hasRenderTexture)
            {
                return OpticMaterialKind.PromotedOpaquePipLens;
            }

            if (IsDedicatedOpticShader(shaderName))
            {
                return OpticMaterialKind.PromotedOpaqueOpticShader;
            }

            if (!isBodySharedMaterial)
            {
                if (IsDedicatedReticleOrLensMaterialName(matName))
                {
                    return OpticMaterialKind.PromotedOpaqueReticle;
                }

                if (renderQueue >= 2400 && renderQueue <= 2500 &&
                    (ContainsAny(matName, CutoutOpticContextTokens) || ContainsAny(goName, CutoutOpticContextTokens)))
                {
                    return OpticMaterialKind.PromotedOpaqueReticle;
                }

                if (!string.IsNullOrEmpty(shaderName) && shaderName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase))
                {
                    if (shaderName.IndexOf("Texture", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (ContainsAny(matName, UnlitTextureReticleTokens))
                        {
                            return OpticMaterialKind.PromotedOpaqueReticle;
                        }
                    }
                    else if (ContainsAny(matName, UnlitColorReticleTokens))
                    {
                        return OpticMaterialKind.PromotedOpaqueReticle;
                    }
                }
            }

            return OpticMaterialKind.OpaqueGunBody;
        }

        public static bool ShouldPromote(OpticMaterialKind kind)
        {
            return kind == OpticMaterialKind.PromotedOpaquePipLens ||
                   kind == OpticMaterialKind.PromotedOpaqueOpticShader ||
                   kind == OpticMaterialKind.PromotedOpaqueReticle;
        }

        private static bool ContainsAny(string text, string[] tokens)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            for (int i = 0; i < tokens.Length; i++)
            {
                if (text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
