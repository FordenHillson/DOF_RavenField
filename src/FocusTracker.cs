using UnityEngine;

namespace MWDoF
{
    /// <summary>
    /// Multi-sample center-weighted world focus tracker with player/vehicle self-hit filtering,
    /// relative deadzone stabilization, and sky fallback.
    /// </summary>
    public sealed class FocusTracker
    {
        private readonly RaycastHit[] _hitBuffer = new RaycastHit[16];
        private float _stableDistance = 25f;

        private static readonly Vector2[] SampleOffsets =
        {
            new Vector2(0.0f, 0.0f),
            new Vector2(0.012f, 0.0f),
            new Vector2(-0.012f, 0.0f),
            new Vector2(0.0f, 0.012f),
            new Vector2(0.0f, -0.012f)
        };

        private static readonly float[] SampleWeights =
        {
            0.50f, 0.125f, 0.125f, 0.125f, 0.125f
        };

        public float RawHitDistance { get; private set; } = 25f;
        public bool IsSkyFallback { get; private set; }
        public string HitObjectName { get; private set; } = "Sky";

        public float Measure(
            Camera worldCam,
            Transform playerRoot,
            Transform seatedVehicleRoot,
            bool isAiming,
            float maxFocusDistance,
            float deadzonePercent)
        {
            if (worldCam == null)
            {
                return _stableDistance;
            }

            float maxDist = Mathf.Max(maxFocusDistance, 25f);
            // Exclude IgnoreRaycast (2), UI (5), and ViewModel layers (23..31) while keeping Default, Terrain, Hitboxes, Vehicles.
            int layerMask = ~( (1 << 2) | (1 << 5) | (1 << 26) | (1 << 27) | (1 << 28) | (1 << 29) );

            int sampleCount = isAiming ? 1 : SampleOffsets.Length;
            float weightedSum = 0f;
            float totalWeight = 0f;
            float centerDist = maxDist;
            string centerHitName = "Sky";
            bool anyHit = false;

            for (int s = 0; s < sampleCount; s++)
            {
                Vector2 off = SampleOffsets[s];
                Ray ray = worldCam.ViewportPointToRay(new Vector3(0.5f + off.x, 0.5f + off.y, 0f));

                int count = Physics.RaycastNonAlloc(ray, _hitBuffer, maxDist, layerMask, QueryTriggerInteraction.Ignore);
                float bestDist = float.MaxValue;
                string bestName = null;

                for (int i = 0; i < count; i++)
                {
                    RaycastHit hit = _hitBuffer[i];
                    Collider col = hit.collider;
                    if (col == null || hit.distance < 0.18f) continue;

                    Transform tf = col.transform;
                    if (playerRoot != null && (tf == playerRoot || tf.IsChildOf(playerRoot))) continue;
                    if (seatedVehicleRoot != null && (tf == seatedVehicleRoot || tf.IsChildOf(seatedVehicleRoot))) continue;

                    if (hit.distance < bestDist)
                    {
                        bestDist = hit.distance;
                        bestName = col.gameObject.name;
                    }
                }

                if (bestDist < float.MaxValue)
                {
                    anyHit = true;
                    float w = isAiming ? 1f : SampleWeights[s];
                    weightedSum += bestDist * w;
                    totalWeight += w;
                    if (s == 0)
                    {
                        centerDist = bestDist;
                        centerHitName = bestName ?? "Hit";
                    }
                }
            }

            float measured;
            if (!anyHit || totalWeight <= 0.001f)
            {
                IsSkyFallback = true;
                RawHitDistance = maxDist;
                HitObjectName = "Sky";
                measured = maxDist;
            }
            else
            {
                IsSkyFallback = false;
                measured = isAiming ? centerDist : (weightedSum / totalWeight);
                RawHitDistance = measured;
                HitObjectName = centerHitName;
            }

            _stableDistance = OpticalModel.ApplyDistanceDeadzone(_stableDistance, measured, deadzonePercent);
            return _stableDistance;
        }
    }
}
