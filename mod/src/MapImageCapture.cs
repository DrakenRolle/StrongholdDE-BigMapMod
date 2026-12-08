using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace BigMapMod
{
    /// <summary>
    /// The capture camera of the map image: a second, disabled camera with the game's settings that
    /// renders one piece of the world at a time into a render texture, and the read-back of that piece.
    ///
    /// Why it leaves the GUI and the game's screen alone:
    /// - Noesis draws the GUI through a render pass that NoesisView enqueues only when the camera being
    ///   rendered is its own (the Main Camera) or stacked on a camera; this camera is neither.
    /// - The camera is not tagged MainCamera, so Camera.main (mouse picking, GameMap) stays the game's.
    /// - It is disabled, so the game's frames never render it; only RenderNow (or the frame path,
    ///   one frame at a time) does.
    /// - The UI layer (5) is left out of the culling mask; the map is on layer 0.
    /// The caller must have brought the scene into the export state (all rows and containers shown,
    /// engine paused) before the first piece and restores it afterwards; this class only touches its
    /// own objects and, between HideHelpers and RestoreHelpers, forceRenderingOff of the two cursor sprites.
    /// </summary>
    internal sealed unsafe class MapImageCapture : IDisposable
    {
        private const int UiLayer = 5;

        private readonly MapImagePlan plan;
        private readonly Action<string> log;
        private GameObject go;
        private Camera cam;
        private RenderTexture full, half, quarter;
        private NativeArray<byte> buffer;
        private float camZ;
        private SpriteRenderer[] hidden;
        private bool[] hiddenWas;

        /// <summary>Rows of the read-back buffer start at the bottom of the piece (Unity's texture layout).</summary>
        public bool BottomUp = true;
        /// <summary>The render texture stores blue first (B8G8R8A8).</summary>
        public bool Bgra;
        /// <summary>Camera.Render() gave nothing; pieces are rendered by enabling the camera for a frame.</summary>
        public bool FramePath;

        public int OutWidth { get { return plan.PieceWidth / plan.Factor; } }
        public int OutHeight { get { return plan.PieceHeight / plan.Factor; } }
        public byte* Pixels { get { return (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(buffer); } }

        private MapImageCapture(MapImagePlan plan, Action<string> log)
        {
            this.plan = plan;
            this.log = log;
        }

        public static MapImageCapture Create(Camera main, MapImagePlan plan, Action<string> log)
        {
            MapImageCapture c = new MapImageCapture(plan, log);
            try
            {
                c.Setup(main);
            }
            catch
            {
                c.Dispose();
                throw;
            }
            return c;
        }

        private void Setup(Camera main)
        {
            if (main == null) throw new InvalidOperationException("the game's camera is missing");
            if (!SystemInfo.supportsAsyncGPUReadback) throw new NotSupportedException("this graphics card cannot read pictures back");
            go = new GameObject("BigMapMod map image camera");
            go.hideFlags = HideFlags.HideAndDontSave;
            cam = go.AddComponent<Camera>();
            cam.enabled = false;
            // CopyFrom takes the game's clip planes, transform, layer and sort settings; the rest is set
            // below so that nothing of the screen (viewport, HDR, MSAA, target) carries over.
            cam.CopyFrom(main);
            cam.enabled = false;
            cam.targetTexture = null;
            cam.rect = new Rect(0f, 0f, 1f, 1f);
            cam.orthographic = true;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            cam.cullingMask = main.cullingMask & ~(1 << UiLayer);
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.allowDynamicResolution = false;
            cam.useOcclusionCulling = false;
            cam.depth = main.depth - 1f;
            cam.orthographicSize = plan.OrthographicSize;
            camZ = main.transform.position.z;
            go.tag = "Untagged";

            UniversalAdditionalCameraData mainData = main.GetComponent<UniversalAdditionalCameraData>();
            // GetComponent first: the component allows only one of itself, and AddComponent gives null if anything
            // (a camera callback that calls GetUniversalAdditionalCameraData) has added it already
            UniversalAdditionalCameraData data = go.GetComponent<UniversalAdditionalCameraData>();
            if (data == null)
                data = go.AddComponent<UniversalAdditionalCameraData>();
            if (data == null)
                throw new InvalidOperationException("could not give the capture camera its pipeline settings");
            data.renderType = CameraRenderType.Base;
            // No post-processing: the game has no Volume, so its post pass only runs a neutral colour LUT,
            // which can move colours by one step; without it the sprites' own colours land in the picture
            // and URP renders straight into the target texture (no intermediate texture, no final blit).
            data.renderPostProcessing = false;
            data.antialiasing = AntialiasingMode.None;
            data.stopNaN = false;
            data.dithering = false;
            data.renderShadows = false;
            data.requiresColorOption = CameraOverrideOption.Off;
            data.requiresDepthOption = CameraOverrideOption.Off;
            int index = -1;
            FieldInfo f = typeof(UniversalAdditionalCameraData).GetField("m_RendererIndex", BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null && mainData != null) index = (int)f.GetValue(mainData);
            data.SetRenderer(index);
            bool sameRenderer = mainData != null && ReferenceEquals(data.scriptableRenderer, mainData.scriptableRenderer);

            // The screen's own LDR format: sRGB in a linear project, plain in a gamma project, so the bytes
            // read back are the bytes the screen would show.
            GraphicsFormat format = SystemInfo.GetGraphicsFormat(DefaultFormat.LDR);
            // Held to the colour space, should a driver answer otherwise: an sRGB target in a gamma project would brighten
            // every pixel (the shaders already write screen values), a plain one in a linear project would darken them.
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            if (!linear && format == GraphicsFormat.R8G8B8A8_SRGB) format = GraphicsFormat.R8G8B8A8_UNorm;
            else if (!linear && format == GraphicsFormat.B8G8R8A8_SRGB) format = GraphicsFormat.B8G8R8A8_UNorm;
            else if (linear && format == GraphicsFormat.R8G8B8A8_UNorm) format = GraphicsFormat.R8G8B8A8_SRGB;
            else if (linear && format == GraphicsFormat.B8G8R8A8_UNorm) format = GraphicsFormat.B8G8R8A8_SRGB;
            if (format == GraphicsFormat.B8G8R8A8_SRGB || format == GraphicsFormat.B8G8R8A8_UNorm) Bgra = true;
            else if (format != GraphicsFormat.R8G8B8A8_SRGB && format != GraphicsFormat.R8G8B8A8_UNorm)
                throw new NotSupportedException("unexpected screen format " + format);
            full = MakeTarget(plan.PieceWidth, plan.PieceHeight, format, 24, "full");
            if (plan.Factor >= 2) half = MakeTarget(plan.PieceWidth / 2, plan.PieceHeight / 2, format, 0, "half");
            if (plan.Factor >= 4) quarter = MakeTarget(plan.PieceWidth / 4, plan.PieceHeight / 4, format, 0, "quarter");
            cam.targetTexture = full;
            cam.ResetAspect();
            buffer = new NativeArray<byte>(OutWidth * OutHeight * 4, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

            log("map image: capture camera ready, pieces " + plan.PieceWidth + "x" + plan.PieceHeight + " rendered, " +
                OutWidth + "x" + OutHeight + " read back, format " + format + ", colour space " + QualitySettings.activeColorSpace +
                ", renderer " + (data.scriptableRenderer != null ? data.scriptableRenderer.GetType().Name : "none") +
                (sameRenderer ? " (the game's)" : " (NOT the game's, index " + index + ")") +
                ", clip " + cam.nearClipPlane + ".." + cam.farClipPlane + " at z " + camZ +
                ", culling mask 0x" + cam.cullingMask.ToString("X") + ", aspect " + cam.aspect +
                ", max texture " + SystemInfo.maxTextureSize + ", graphics " + SystemInfo.graphicsDeviceType);
        }

        private static RenderTexture MakeTarget(int w, int h, GraphicsFormat format, int depth, string name)
        {
            RenderTextureDescriptor d = new RenderTextureDescriptor(w, h, format, depth);
            d.msaaSamples = 1;
            d.useMipMap = false;
            d.autoGenerateMips = false;
            RenderTexture rt = new RenderTexture(d);
            rt.name = "BigMapMod map image " + name;
            rt.hideFlags = HideFlags.HideAndDontSave;
            // Bilinear on the source of each halving blit: a bilinear sample in the middle of four texels
            // is exactly their average, so two halvings are an exact 4x4 average.
            rt.filterMode = FilterMode.Bilinear;
            rt.wrapMode = TextureWrapMode.Clamp;
            if (!rt.Create()) throw new InvalidOperationException("could not create a " + w + "x" + h + " render texture");
            return rt;
        }

        private RenderTexture Source
        {
            get { return quarter != null ? quarter : half != null ? half : full; }
        }

        private void Place(double camX, double camY)
        {
            cam.transform.position = new Vector3((float)camX, (float)camY, camZ);
        }

        private void Downsample()
        {
            if (half == null) return;
            // Blit leaves its target active; the game does not expect a render texture to be active
            RenderTexture before = RenderTexture.active;
            Graphics.Blit(full, half);
            if (quarter != null) Graphics.Blit(half, quarter);
            RenderTexture.active = before;
        }

        /// <summary>
        /// FNV-1a over every 13th pixel of the read-back piece: rendering the same piece at the start and
        /// at the end of the export must give the same value, otherwise something moved in between.
        /// </summary>
        public uint Fingerprint()
        {
            byte* p = Pixels;
            uint h = 2166136261;
            long n = (long)OutWidth * OutHeight * 4;
            for (long i = 0; i < n; i += 13 * 4)
            {
                h = (h ^ p[i]) * 16777619;
                h = (h ^ p[i + 1]) * 16777619;
                h = (h ^ p[i + 2]) * 16777619;
            }
            return h;
        }

        /// <summary>A copy of the read-back piece (for comparing two renders).</summary>
        public byte[] Snapshot()
        {
            byte[] a = new byte[buffer.Length];
            buffer.CopyTo(a);
            return a;
        }

        private void ReadBack()
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.RequestIntoNativeArray(ref buffer, Source, 0);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("reading the piece back from the graphics card failed");
        }

        /// <summary>
        /// Renders the piece whose camera centre is (camX, camY) and reads it into Pixels. Call it from a
        /// coroutine step (not from a render callback: URP refuses recursive rendering).
        /// </summary>
        public void RenderNow(double camX, double camY)
        {
            Place(camX, camY);
            cam.Render();
            Downsample();
            ReadBack();
        }

        /// <summary>
        /// The frame path, first half: the camera takes part in the game's next frame (it renders before the
        /// Main Camera, into its own texture). The caller yields WaitForEndOfFrame and then calls Collect.
        /// </summary>
        public void Arm(double camX, double camY)
        {
            Place(camX, camY);
            cam.enabled = true;
        }

        /// <summary>The frame path, second half: switches the camera off again and reads the piece.</summary>
        public void Collect()
        {
            cam.enabled = false;
            Downsample();
            ReadBack();
        }

        /// <summary>The read-back piece into its place in the band (pointer work stays here: the export is an iterator).</summary>
        public void CopyTo(MapImageBands bands, int column)
        {
            bands.Copy(Pixels, OutWidth, OutHeight, BottomUp, Bgra, column);
        }

        /// <summary>First row of the read-back piece (band b, column c) with anything in it; BandRows(b) if none.</summary>
        public int FirstContentRow(int band, int column)
        {
            return plan.FirstContentRow(Pixels, OutWidth, OutHeight, BottomUp, band, column);
        }

        public void Stats(out double contentShare, out bool uniform)
        {
            MapImagePlan.Stats(Pixels, OutWidth, OutHeight, 7, out contentShare, out uniform);
        }

        /// <summary>Keeps the game's two cursor sprites out of the picture (they follow the mouse).</summary>
        public void HideHelpers()
        {
            List<SpriteRenderer> list = new List<SpriteRenderer>();
            foreach (string name in new[] { "mouseCursorGO", "mouseCursorGO2" })
            {
                FieldInfo f = typeof(GameMap).GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                GameObject g = f != null && GameMap.instance != null ? f.GetValue(GameMap.instance) as GameObject : null;
                SpriteRenderer r = g != null ? g.GetComponent<SpriteRenderer>() : null;
                if (r != null) list.Add(r);
            }
            hidden = list.ToArray();
            hiddenWas = new bool[hidden.Length];
            for (int i = 0; i < hidden.Length; i++)
            {
                hiddenWas[i] = hidden[i].forceRenderingOff;
                hidden[i].forceRenderingOff = true;
            }
        }

        public void RestoreHelpers()
        {
            if (hidden == null) return;
            for (int i = 0; i < hidden.Length; i++)
                if (hidden[i] != null) hidden[i].forceRenderingOff = hiddenWas[i];
            hidden = null;
        }

        public void Dispose()
        {
            RestoreHelpers();
            if (cam != null)
            {
                cam.enabled = false;
                cam.targetTexture = null;
            }
            if (go != null) UnityEngine.Object.Destroy(go);
            go = null;
            cam = null;
            if (buffer.IsCreated)
            {
                // a read-back still in flight would write into freed memory
                AsyncGPUReadback.WaitAllRequests();
                buffer.Dispose();
            }
            Free(ref full);
            Free(ref half);
            Free(ref quarter);
        }

        private static void Free(ref RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            UnityEngine.Object.Destroy(rt);
            rt = null;
        }
    }
}
