using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Pie.GameUse
{
    /// <summary>
    /// Declarative, fail-closed five-mask physics LayerMask governance for GameUse v2.
    ///
    /// - WalkBlockerMask is derived automatically from Unity's Layer Collision Matrix
    ///   (Physics.GetIgnoreLayerCollision) for the player's physics layer.
    /// - OcclusionMask, ActorMask, ItemMask, and ZoneMask resolve explicitly by layer
    ///   names; any missing layer fails closed with "missing_layer:&lt;name&gt;" rather than
    ///   silently evaluating to mask 0.
    /// - FormatSaturationDiagnostic reports the top 3 layers saturating a NonAlloc
    ///   OverlapSphere buffer so oversized masks are immediately diagnosable.
    /// </summary>
    public sealed class PieLayerProfile
    {
        public int PlayerLayer { get; }
        public int WalkBlockerMask { get; }
        public int OcclusionMask { get; }
        public int ActorMask { get; }
        public int ItemMask { get; }
        public int ZoneMask { get; }

        private PieLayerProfile(
            int playerLayer,
            int walkBlockerMask,
            int occlusionMask,
            int actorMask,
            int itemMask,
            int zoneMask)
        {
            PlayerLayer = playerLayer;
            WalkBlockerMask = walkBlockerMask;
            OcclusionMask = occlusionMask;
            ActorMask = actorMask;
            ItemMask = itemMask;
            ZoneMask = zoneMask;
        }

        /// <summary>
        /// Derives the exact LayerMask that physically collides with <paramref name="playerLayer"/>
        /// using Unity's Physics Layer Collision Matrix.
        /// </summary>
        public static int DeriveWalkBlockerMask(int playerLayer, bool excludeSelfLayer = false)
        {
            if (playerLayer < 0 || playerLayer > 31)
                throw new ArgumentOutOfRangeException(nameof(playerLayer), "Unity layer index must be in [0, 31].");

            int mask = 0;
            for (int layer = 0; layer < 32; layer++)
            {
                if (excludeSelfLayer && layer == playerLayer) continue;
                if (!Physics.GetIgnoreLayerCollision(playerLayer, layer))
                    mask |= 1 << layer;
            }
            return mask;
        }

        /// <summary>
        /// Resolves layer names into a bitmask, failing closed if any declared name is absent.
        /// </summary>
        public static bool TryResolveNamedMask(IEnumerable<string> layerNames, out int mask, out string error)
        {
            mask = 0;
            error = null;
            if (layerNames == null) return true;

            foreach (var rawName in layerNames)
            {
                var name = rawName?.Trim();
                if (string.IsNullOrEmpty(name))
                {
                    mask = 0;
                    error = "missing_layer:<empty>";
                    return false;
                }
                int layer = LayerMask.NameToLayer(name);
                if (layer < 0 || layer > 31)
                {
                    mask = 0;
                    error = "missing_layer:" + name;
                    return false;
                }
                mask |= 1 << layer;
            }
            return true;
        }

        public static bool TryCreate(
            int playerLayer,
            IEnumerable<string> occlusionLayers,
            IEnumerable<string> actorLayers,
            IEnumerable<string> itemLayers,
            IEnumerable<string> zoneLayers,
            out PieLayerProfile profile,
            out string error,
            bool excludeSelfLayerFromWalk = false)
        {
            profile = null;
            error = null;
            if (playerLayer < 0 || playerLayer > 31)
            {
                error = "invalid_player_layer:" + playerLayer;
                return false;
            }

            if (!TryResolveNamedMask(occlusionLayers, out int occlusionMask, out error)) return false;
            if (!TryResolveNamedMask(actorLayers, out int actorMask, out error)) return false;
            if (!TryResolveNamedMask(itemLayers, out int itemMask, out error)) return false;
            if (!TryResolveNamedMask(zoneLayers, out int zoneMask, out error)) return false;

            int walkMask = DeriveWalkBlockerMask(playerLayer, excludeSelfLayerFromWalk);
            profile = new PieLayerProfile(playerLayer, walkMask, occlusionMask, actorMask, itemMask, zoneMask);
            return true;
        }

        /// <summary>
        /// Formats the top 3 layers occupying a saturated NonAlloc collider buffer.
        /// </summary>
        public static string FormatSaturationDiagnostic(Collider[] buffer, int count)
        {
            if (buffer == null || count <= 0) return "saturated(0)";
            int limit = Math.Min(count, buffer.Length);
            var counts = new int[32];
            for (int i = 0; i < limit; i++)
            {
                var c = buffer[i];
                if (c == null) continue;
                int layer = c.gameObject.layer;
                if (layer >= 0 && layer < 32) counts[layer]++;
            }

            var top = new List<(int layer, int hits)>(4);
            for (int layer = 0; layer < 32; layer++)
            {
                if (counts[layer] > 0) top.Add((layer, counts[layer]));
            }
            top.Sort((a, b) => b.hits != a.hits ? b.hits.CompareTo(a.hits) : a.layer.CompareTo(b.layer));

            var sb = new StringBuilder();
            sb.Append("saturated(").Append(limit).Append("):");
            int shown = Math.Min(3, top.Count);
            for (int i = 0; i < shown; i++)
            {
                if (i > 0) sb.Append(',');
                string name = LayerMask.LayerToName(top[i].layer);
                if (string.IsNullOrEmpty(name)) name = "Layer" + top[i].layer;
                sb.Append(name).Append('=').Append(top[i].hits);
            }
            return sb.ToString();
        }
    }
}
