using System;
using System.Collections.Generic;
using UnityEngine;

namespace Pie.GameUse
{
    public readonly struct PieOverlapResult
    {
        public readonly int Count;
        public readonly bool Saturated;
        public readonly string SaturationDiagnostic;

        public PieOverlapResult(int count, bool saturated, string saturationDiagnostic)
        {
            Count = count;
            Saturated = saturated;
            SaturationDiagnostic = saturationDiagnostic;
        }
    }

    public readonly struct PieZoneProximity
    {
        public readonly bool Inside;
        public readonly float DistanceToEdge;

        public PieZoneProximity(bool inside, float distanceToEdge)
        {
            Inside = inside;
            DistanceToEdge = distanceToEdge;
        }
    }

    /// <summary>
    /// Game-neutral spatial perception helper for GameUse v2:
    /// - Epoch-scoped colliderInstanceId -> entity O(1) cache (cleared on epoch change).
    /// - Explicit player self-collider exclusion (safe even when player shares a layer with NPCs).
    /// - Bounded NonAlloc OverlapSphere with saturation diagnostics.
    /// - Point-to-point LOS verification (ignores triggers, excludes self, allows hitting target).
    /// - Trigger/Zone inside + edge-distance evaluation without relying on horizontal raycasts.
    /// </summary>
    public sealed class PieSpatialProbe<TEntity> where TEntity : class
    {
        private readonly Dictionary<int, TEntity> entityCache = new Dictionary<int, TEntity>();
        private readonly HashSet<int> selfColliderIds = new HashSet<int>();
        private readonly RaycastHit[] losBuffer = new RaycastHit[16];
        private string epoch;

        public string CurrentEpoch => epoch;
        public int CachedColliderCount => entityCache.Count;

        /// <summary>
        /// Ensures caches belong to <paramref name="nextEpoch"/>; clears all cached
        /// handles and self-collider ids whenever the epoch changes.
        /// </summary>
        public bool EnsureEpoch(string nextEpoch)
        {
            if (string.Equals(epoch, nextEpoch, StringComparison.Ordinal)) return false;
            epoch = nextEpoch;
            entityCache.Clear();
            selfColliderIds.Clear();
            return true;
        }

        public void SetSelfColliders(IEnumerable<int> colliderInstanceIds)
        {
            selfColliderIds.Clear();
            if (colliderInstanceIds == null) return;
            foreach (int id in colliderInstanceIds) selfColliderIds.Add(id);
        }

        public bool IsSelf(Collider collider, Rigidbody selfRigidbody = null)
        {
            if (collider == null) return false;
            if (selfColliderIds.Contains(collider.GetInstanceID())) return true;
            if (selfRigidbody != null && ReferenceEquals(collider.attachedRigidbody, selfRigidbody)) return true;
            return false;
        }

        /// <summary>
        /// Resolves a collider to its owning entity via an O(1) epoch-scoped cache.
        /// Dead or pooled-inactive entities fail <paramref name="isAlive"/> and are re-resolved.
        /// </summary>
        public TEntity ResolveEntity(
            Collider collider,
            Func<Collider, TEntity> resolver,
            Func<TEntity, bool> isAlive)
        {
            if (collider == null || resolver == null) return null;
            int id = collider.GetInstanceID();
            if (entityCache.TryGetValue(id, out var cached))
            {
                if (cached != null && (isAlive == null || isAlive(cached))) return cached;
                entityCache.Remove(id);
            }

            var resolved = resolver(collider);
            if (resolved != null && (isAlive == null || isAlive(resolved)))
            {
                entityCache[id] = resolved;
                return resolved;
            }
            return null;
        }

        /// <summary>
        /// Runs a bounded NonAlloc OverlapSphere, filters out player self-colliders
        /// in-place, and reports saturation diagnostics if the raw buffer filled up.
        /// </summary>
        public PieOverlapResult OverlapBounded(
            Vector3 center,
            float radius,
            int layerMask,
            QueryTriggerInteraction triggers,
            Collider[] buffer,
            Rigidbody selfRigidbody = null)
        {
            if (buffer == null || buffer.Length == 0 || radius <= 0f || layerMask == 0)
                return new PieOverlapResult(0, false, null);

            int rawCount = Physics.OverlapSphereNonAlloc(center, radius, buffer, layerMask, triggers);
            bool saturated = rawCount >= buffer.Length;
            string diagnostic = saturated ? PieLayerProfile.FormatSaturationDiagnostic(buffer, rawCount) : null;

            int write = 0;
            int limit = Math.Min(rawCount, buffer.Length);
            for (int i = 0; i < limit; i++)
            {
                var c = buffer[i];
                if (c == null || IsSelf(c, selfRigidbody)) continue;
                buffer[write++] = c;
            }
            for (int i = write; i < limit; i++) buffer[i] = null;

            return new PieOverlapResult(write, saturated, diagnostic);
        }

        /// <summary>
        /// Point-to-point Line-Of-Sight check against <paramref name="occlusionMask"/>.
        /// Ignores self-colliders and treats hits on <paramref name="targetCollider"/>
        /// (or colliders sharing <paramref name="targetRigidbody"/>) as unobstructed.
        /// </summary>
        public bool HasLineOfSight(
            Vector3 eye,
            Vector3 target,
            int occlusionMask,
            Collider targetCollider = null,
            Rigidbody targetRigidbody = null,
            Rigidbody selfRigidbody = null)
        {
            Vector3 delta = target - eye;
            float distance = delta.magnitude;
            if (distance <= 0.001f || occlusionMask == 0) return true;

            Vector3 dir = delta / distance;
            int hitCount = Physics.RaycastNonAlloc(eye, dir, losBuffer, distance, occlusionMask, QueryTriggerInteraction.Ignore);
            int limit = Math.Min(hitCount, losBuffer.Length);
            bool saturated = hitCount >= losBuffer.Length;

            float nearestBlocker = float.PositiveInfinity;
            float targetHitDist = distance;
            for (int i = 0; i < limit; i++)
            {
                var hit = losBuffer[i];
                var col = hit.collider;
                if (col == null || IsSelf(col, selfRigidbody)) continue;
                bool isTarget = ReferenceEquals(col, targetCollider)
                    || (targetRigidbody != null && ReferenceEquals(col.attachedRigidbody, targetRigidbody));
                if (isTarget)
                {
                    if (hit.distance < targetHitDist) targetHitDist = hit.distance;
                }
                else if (hit.distance < nearestBlocker)
                {
                    nearestBlocker = hit.distance;
                }
            }

            // RaycastNonAlloc does not guarantee closest-first hit ordering: when
            // the buffer saturates, a nearer blocker may have been dropped even if
            // a farther blocker or target is present. Always fail closed.
            if (saturated) return false;
            return nearestBlocker >= targetHitDist - 0.01f;
        }

        /// <summary>
        /// Evaluates whether <paramref name="selfPos"/> is inside a zone collider and
        /// its distance to the zone edge, safe for trigger volumes and interior points.
        /// Rejects disabled/inactive colliders because Unity's Collider.ClosestPoint
        /// returns the input point unchanged when disabled.
        /// </summary>
        public static PieZoneProximity EvaluateZone(Vector3 selfPos, Collider zoneCollider)
        {
            if (zoneCollider == null || !zoneCollider.enabled || !zoneCollider.gameObject.activeInHierarchy)
                return new PieZoneProximity(false, float.PositiveInfinity);
            Vector3 closest = zoneCollider.ClosestPoint(selfPos);
            float dist = (closest - selfPos).magnitude;
            bool inside = dist <= 0.001f;
            return new PieZoneProximity(inside, inside ? 0f : dist);
        }
    }
}
