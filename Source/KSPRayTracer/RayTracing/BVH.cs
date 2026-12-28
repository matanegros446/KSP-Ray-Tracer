using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace KSPRayTracer
{
    // Structures uploaded to the GPU. The layout must match RayTracerGICore.hlsl EXACTLY.

    [StructLayout(LayoutKind.Sequential)]
    public struct GpuNode            // 32 bytes
    {
        public Vector3 bmin;
        public int leftFirst;        // inner: index of the left child (the right one is +1). leaf: first primitive
        public Vector3 bmax;
        public int count;            // 0 = inner node, >0 = leaf with 'count' primitives
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GpuTri             // 36 bytes, edges precomputed for Möller–Trumbore
    {
        public Vector3 v0;
        public Vector3 e1;
        public Vector3 e2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GpuInstance        // 64 bytes
    {
        public Vector4 r0, r1, r2;   // rows of the world (camera-relative) -> object matrix
        public int nodeOffset;
        public int triOffset;
        public int pad0;
        public int pad1;
    }

    /// <summary>
    /// BVH builder with binned SAH. It works the same for triangles (BLAS) and for instances (TLAS):
    /// it takes the box and centroid of each primitive and returns the nodes plus the final primitive order.
    /// The children of an inner node are always contiguous (left = leftFirst, right = leftFirst + 1).
    /// </summary>
    public static class BVHBuilder
    {
        const int Bins = 12;
        const int MaxDepth = 30;          // the shader uses a stack of 40, so it never overflows
        const int SahMaxDepth = 16;       // deeper than this it splits at the median: with a very unbalanced SAH it could reach
                                          // MaxDepth with leaves of thousands of triangles (extremely expensive rays)
        const float TraversalCost = 1f;

        struct WorkItem { public int node, start, end, depth; }

        // Buffers are reused so the TLAS, rebuilt every frame, generates no garbage.
        // Per-thread buffers: the BLASes are built on a background thread and the TLAS on the main one.
        // There are 3 * Bins bins: one set per axis (x, y, z).
        [ThreadStatic] static Stack<WorkItem> work;
        [ThreadStatic] static int[] binCount;
        [ThreadStatic] static Vector3[] binMin;
        [ThreadStatic] static Vector3[] binMax;
        [ThreadStatic] static float[] leftArea;
        [ThreadStatic] static int[] leftCount;
        [ThreadStatic] static float[] sortKeys;
        [ThreadStatic] static int[] sortItems;

        static void EnsureThreadBuffers()
        {
            if (work != null) return;
            work = new Stack<WorkItem>(64);
            binCount = new int[3 * Bins];
            binMin = new Vector3[3 * Bins];
            binMax = new Vector3[3 * Bins];
            leftArea = new float[Bins - 1];
            leftCount = new int[Bins - 1];
            sortKeys = new float[256];
            sortItems = new int[256];
        }

        static int NextPow2(int v)
        {
            int p = 1;
            while (p < v) p <<= 1;
            return p;
        }

        public static void Build(Vector3[] pmin, Vector3[] pmax, Vector3[] cent, int count, int maxLeaf,
                                 List<GpuNode> nodes, int[] order)
        {
            EnsureThreadBuffers();
            nodes.Clear();
            for (int i = 0; i < count; i++) order[i] = i;
            if (count == 0)
            {
                nodes.Add(new GpuNode { bmin = Vector3.zero, bmax = Vector3.zero, leftFirst = 0, count = 0 });
                return;
            }

            nodes.Add(default(GpuNode));
            work.Clear();
            work.Push(new WorkItem { node = 0, start = 0, end = count, depth = 0 });

            while (work.Count > 0)
            {
                WorkItem w = work.Pop();
                int n = w.end - w.start;

                // Boxes of the node and of the centroids
                Vector3 bmin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 bmax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                Vector3 cmin = bmin, cmax = bmax;
                for (int i = w.start; i < w.end; i++)
                {
                    int p = order[i];
                    bmin = Vector3.Min(bmin, pmin[p]);
                    bmax = Vector3.Max(bmax, pmax[p]);
                    cmin = Vector3.Min(cmin, cent[p]);
                    cmax = Vector3.Max(cmax, cent[p]);
                }

                GpuNode node = new GpuNode { bmin = bmin, bmax = bmax };

                if (n <= maxLeaf || w.depth >= MaxDepth)
                {
                    node.leftFirst = w.start;
                    node.count = n;
                    nodes[w.node] = node;
                    continue;
                }

                Vector3 ext = cmax - cmin;
                int axis = 0;
                if (ext.y > ext.x) axis = 1;
                if (ext.z > ext[axis]) axis = 2;
                float extent = ext[axis];

                int mid = -1;
                if (extent > 1e-9f && w.depth < SahMaxDepth)
                {
                    mid = SahSplit(pmin, pmax, cent, order, w.start, w.end, cmin, ext, HalfArea(bmin, bmax), n, maxLeaf);
                    if (mid == -2)
                    {
                        // SAH says it is better to leave a leaf
                        node.leftFirst = w.start;
                        node.count = n;
                        nodes[w.node] = node;
                        continue;
                    }
                }
                if (mid <= w.start || mid >= w.end)
                    mid = MedianSplit(cent, order, w.start, w.end, axis);

                int left = nodes.Count;
                nodes.Add(default(GpuNode));
                nodes.Add(default(GpuNode));
                node.leftFirst = left;
                node.count = 0;
                nodes[w.node] = node;

                work.Push(new WorkItem { node = left + 1, start = mid, end = w.end, depth = w.depth + 1 });
                work.Push(new WorkItem { node = left, start = w.start, end = mid, depth = w.depth + 1 });
            }
        }

        static int BinOf(float value, float min, float scale)
        {
            int b = (int)((value - min) * scale);
            return b < 0 ? 0 : b > Bins - 1 ? Bins - 1 : b;
        }

        static void AddToBin(int b, Vector3 lo, Vector3 hi)
        {
            binCount[b]++;
            Vector3 mn = binMin[b], mx = binMax[b];
            binMin[b] = new Vector3(lo.x < mn.x ? lo.x : mn.x, lo.y < mn.y ? lo.y : mn.y, lo.z < mn.z ? lo.z : mn.z);
            binMax[b] = new Vector3(hi.x > mx.x ? hi.x : mx.x, hi.y > mx.y ? hi.y : mx.y, hi.z > mx.z ? hi.z : mx.z);
        }

        /// <summary>
        /// Binned SAH on all three axes, not just the longest one: for flat parts, L shapes or buildings the best
        /// split is often on another axis. A better tree visits fewer nodes and triangles per ray, and the
        /// closest hit is still exactly the same.
        /// </summary>
        /// <returns>partition index, -1 if there was no useful split, -2 if a leaf is better</returns>
        static int SahSplit(Vector3[] pmin, Vector3[] pmax, Vector3[] cent, int[] order, int start, int end,
                            Vector3 cmin, Vector3 ext, float parentArea, int n, int maxLeaf)
        {
            Vector3 emptyMin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 emptyMax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            for (int b = 0; b < 3 * Bins; b++)
            {
                binCount[b] = 0;
                binMin[b] = emptyMin;
                binMax[b] = emptyMax;
            }
            // Scale 0 = axis with no extent, not evaluated
            Vector3 scale = new Vector3(ext.x > 1e-9f ? Bins / ext.x : 0f, ext.y > 1e-9f ? Bins / ext.y : 0f, ext.z > 1e-9f ? Bins / ext.z : 0f);
            // Axes written out by hand: Vector3's indexer is a switch and this loop is the expensive part of the build
            bool ux = scale.x != 0f, uy = scale.y != 0f, uz = scale.z != 0f;
            for (int i = start; i < end; i++)
            {
                int p = order[i];
                Vector3 c = cent[p], lo = pmin[p], hi = pmax[p];
                if (ux) AddToBin(BinOf(c.x, cmin.x, scale.x), lo, hi);
                if (uy) AddToBin(Bins + BinOf(c.y, cmin.y, scale.y), lo, hi);
                if (uz) AddToBin(2 * Bins + BinOf(c.z, cmin.z, scale.z), lo, hi);
            }

            // Sweep left to right and right to left, per axis
            float bestCost = float.MaxValue;
            int bestAxis = -1, bestSplit = -1;
            for (int axis = 0; axis < 3; axis++)
            {
                if (scale[axis] == 0f) continue;
                int o = axis * Bins;
                Vector3 lmin = emptyMin, lmax = emptyMax;
                int lc = 0;
                for (int b = 0; b < Bins - 1; b++)
                {
                    lc += binCount[o + b];
                    if (binCount[o + b] > 0) { lmin = Vector3.Min(lmin, binMin[o + b]); lmax = Vector3.Max(lmax, binMax[o + b]); }
                    leftCount[b] = lc;
                    leftArea[b] = lc > 0 ? HalfArea(lmin, lmax) : 0f;
                }
                Vector3 rmin = emptyMin, rmax = emptyMax;
                int rc = 0;
                for (int b = Bins - 1; b > 0; b--)
                {
                    rc += binCount[o + b];
                    if (binCount[o + b] > 0) { rmin = Vector3.Min(rmin, binMin[o + b]); rmax = Vector3.Max(rmax, binMax[o + b]); }
                    int l = leftCount[b - 1];
                    if (l == 0 || rc == 0) continue;
                    float cost = leftArea[b - 1] * l + HalfArea(rmin, rmax) * rc;
                    if (cost < bestCost) { bestCost = cost; bestAxis = axis; bestSplit = b; }
                }
            }
            if (bestSplit < 0) return -1;

            float splitCost = TraversalCost + bestCost / Mathf.Max(parentArea, 1e-12f);
            if (splitCost >= n && n <= maxLeaf * 4) return -2;

            // In-place partition: bins < bestSplit go to the left
            float bestScale = scale[bestAxis], bestMin = cmin[bestAxis];
            int i0 = start, i1 = end - 1;
            while (i0 <= i1)
            {
                int p = order[i0];
                if (BinOf(cent[p][bestAxis], bestMin, bestScale) < bestSplit) i0++;
                else { order[i0] = order[i1]; order[i1] = p; i1--; }
            }
            return i0;
        }

        static int MedianSplit(Vector3[] cent, int[] order, int start, int end, int axis)
        {
            int n = end - start;
            if (sortKeys.Length < n)
            {
                sortKeys = new float[NextPow2(n)];
                sortItems = new int[sortKeys.Length];
            }
            for (int i = 0; i < n; i++)
            {
                sortItems[i] = order[start + i];
                sortKeys[i] = cent[sortItems[i]][axis];
            }
            Array.Sort(sortKeys, sortItems, 0, n);
            Array.Copy(sortItems, 0, order, start, n);
            return start + n / 2;
        }

        public static float HalfArea(Vector3 mn, Vector3 mx)
        {
            Vector3 d = mx - mn;
            if (d.x < 0f || d.y < 0f || d.z < 0f) return 0f;
            return d.x * d.y + d.y * d.z + d.z * d.x;
        }
    }
}
