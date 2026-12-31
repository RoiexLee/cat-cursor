using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

/// Direct3D 11 2-pass skinned mesh + outline/shadow renderer for Character Pack v1.
/// Shares Renderer.Shared's D3D11 device/context and restores default pipeline state after each draw.
sealed unsafe class PackRenderer
{
    static PackRenderer shared;
    static readonly object gate = new object();
    public static PackRenderer Shared { get { lock (gate) return shared ?? (shared = new PackRenderer()); } }

    int deviceGen = -1;
    int msaaSamples = 4;
    IntPtr vsPack, psPack, vsQuad, psOutline, inputLayout, depthState, rastState, sampClamp, sampBorder;
    IntPtr cbParams, cbSkin, cbPart;
    readonly SkinMat[] skinScratch = new SkinMat[1024];

    sealed class Target
    {
        public int w, h;
        public IntPtr msaaColor, msaaRtv, depthTex, dsv, resolvedTex, resolvedRtv, resolvedSrv, outTex, outRtv, staging;
        public long used;
    }
    readonly List<Target> targets = new List<Target>();
    long clock;

    sealed class ModelAssets : IDisposable
    {
        public string packRoot;
        public PackRig rig;
        public IntPtr vb, ib;
        public readonly IntPtr[] tex = new IntPtr[4];
        public readonly IntPtr[] srv = new IntPtr[4];
        public void Dispose()
        {
            Renderer.Release(ref vb); Renderer.Release(ref ib);
            for (int i = 0; i < 4; i++) { Renderer.Release(ref srv[i]); Renderer.Release(ref tex[i]); }
        }
    }
    ModelAssets current, previous;

    [StructLayout(LayoutKind.Sequential)]
    struct Params { public V4 view, crop, info, edge, misc; }
    [StructLayout(LayoutKind.Sequential)]
    struct SubData { public IntPtr sysMem; public uint pitch, slicePitch; }
    [StructLayout(LayoutKind.Sequential)]
    struct InputElem { public IntPtr semantic; public uint index, format, slot, offset, slotClass, stepRate; }
    [StructLayout(LayoutKind.Sequential)]
    struct DepthOp { public int fail, depthFail, pass, func; }
    [StructLayout(LayoutKind.Sequential)]
    struct DepthDesc { public int depthEnable, writeMask, depthFunc, stencilEnable; public byte readMask, writeMaskSt; public DepthOp front, back; }
    [StructLayout(LayoutKind.Sequential)]
    struct RastDesc { public int fill, cull, ccw, bias; public float biasClamp, slopeBias; public int depthClip, scissor, msaa, aaLine; }
    [StructLayout(LayoutKind.Sequential)]
    struct SampDesc { public int filter, u, v, w; public float mipBias; public uint maxAniso; public int cmpFunc; public float b0, b1, b2, b3, minLod, maxLod; }

    static void* Fn(IntPtr o, int i) => Renderer.Fn(o, i);
    static void Ok(int hr, string what) => Renderer.Ok(hr, what);

    void EnsureDevice()
    {
        var r = Renderer.Shared;
        if (deviceGen == r.Generation && vsPack != IntPtr.Zero) return;
        ReleaseDeviceResources();
        IntPtr dev = r.dev;
        // Check 4x MSAA support for BGRA8 (87) and D32F (40)
        uint qColor = 0, qDepth = 0;
        var checkMsaa = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, uint*, int>)Fn(dev, 30);
        bool ok4 = checkMsaa(dev, 87, 4, &qColor) == 0 && qColor > 0 && checkMsaa(dev, 40, 4, &qDepth) == 0 && qDepth > 0;
        msaaSamples = ok4 ? 4 : 1;

        IntPtr bPackVS = Renderer.CompileShader("pack.hlsl", "packVS", "vs_4_0");
        IntPtr bPackFS = Renderer.CompileShader("pack.hlsl", "packFS", "ps_4_0");
        IntPtr bQuadVS = Renderer.CompileShader("pack.hlsl", "quadVS", "vs_4_0");
        IntPtr bOutFS = Renderer.CompileShader("pack.hlsl", "outlineFS", "ps_4_0");
        try
        {
            IntPtr s;
            var makeVS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 12);
            var makePS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 15);
            Ok(makeVS(dev, Renderer.Ptr(bPackVS), Renderer.Size(bPackVS), IntPtr.Zero, &s), "packVS"); vsPack = s;
            Ok(makePS(dev, Renderer.Ptr(bPackFS), Renderer.Size(bPackFS), IntPtr.Zero, &s), "packFS"); psPack = s;
            Ok(makeVS(dev, Renderer.Ptr(bQuadVS), Renderer.Size(bQuadVS), IntPtr.Zero, &s), "quadVS"); vsQuad = s;
            Ok(makePS(dev, Renderer.Ptr(bOutFS), Renderer.Size(bOutFS), IntPtr.Zero, &s), "outlineFS"); psOutline = s;

            IntPtr sTex = Marshal.StringToHGlobalAnsi("TEXCOORD"), sIdx = Marshal.StringToHGlobalAnsi("BLENDINDICES");
            try
            {
                InputElem* elems = stackalloc InputElem[4];
                elems[0] = new InputElem { semantic = sTex, index = 0, format = 2, offset = 0 };    // float4 pu
                elems[1] = new InputElem { semantic = sTex, index = 1, format = 2, offset = 16 };   // float4 nv
                elems[2] = new InputElem { semantic = sTex, index = 2, format = 2, offset = 32 };   // float4 weight
                elems[3] = new InputElem { semantic = sIdx, index = 0, format = 3, offset = 48 };   // uint4 joints
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, InputElem*, uint, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 11))(
                    dev, elems, 4, Renderer.Ptr(bPackVS), Renderer.Size(bPackVS), &s), "InputLayout");
                inputLayout = s;
            }
            finally { Marshal.FreeHGlobal(sTex); Marshal.FreeHGlobal(sIdx); }
        }
        finally
        {
            Renderer.Release(ref bPackVS); Renderer.Release(ref bPackFS);
            Renderer.Release(ref bQuadVS); Renderer.Release(ref bOutFS);
        }

        // DepthStencilState: depth enabled, write all, LESS_EQUAL (4)
        var ds = new DepthDesc
        {
            depthEnable = 1, writeMask = 1, depthFunc = 4, stencilEnable = 0, readMask = 0xFF, writeMaskSt = 0xFF,
            front = new DepthOp { fail = 1, depthFail = 1, pass = 1, func = 8 },
            back = new DepthOp { fail = 1, depthFail = 1, pass = 1, func = 8 }
        };
        IntPtr st;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, DepthDesc*, IntPtr*, int>)Fn(dev, 21))(dev, &ds, &st), "DepthStencilState");
        depthState = st;

        // RasterizerState: solid (3), CULL_NONE (1), depthClip=1, msaa=1
        var rs = new RastDesc { fill = 3, cull = 1, depthClip = 1, msaa = msaaSamples > 1 ? 1 : 0 };
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, RastDesc*, IntPtr*, int>)Fn(dev, 22))(dev, &rs, &st), "RasterizerState");
        rastState = st;

        // Samplers: clamp (3) and border-zero (4) with MIN_MAG_MIP_LINEAR (0x15)
        var sc = new SampDesc { filter = 0x15, u = 3, v = 3, w = 3, maxAniso = 1, cmpFunc = 8, minLod = 0, maxLod = float.MaxValue };
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, SampDesc*, IntPtr*, int>)Fn(dev, 23))(dev, &sc, &st), "ClampSampler");
        sampClamp = st;
        var sb = new SampDesc { filter = 0x15, u = 4, v = 4, w = 4, maxAniso = 1, cmpFunc = 8, minLod = 0, maxLod = float.MaxValue };
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, SampDesc*, IntPtr*, int>)Fn(dev, 23))(dev, &sb, &st), "BorderSampler");
        sampBorder = st;

        cbParams = MakeBuffer(dev, sizeof(Params), 4, null);
        cbSkin = MakeBuffer(dev, sizeof(SkinMat) * 1024, 4, null);
        cbPart = MakeBuffer(dev, 16, 4, null);
        deviceGen = r.Generation;
    }

    static IntPtr MakeBuffer(IntPtr dev, int size, int bind, void* initData)
    {
        var d = new Renderer.Buf { size = (size + 15) / 16 * 16, bind = bind };
        if (bind != 4) d.size = size;
        SubData sd = default;
        if (initData != null) sd = new SubData { sysMem = (IntPtr)initData };
        IntPtr p;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, Renderer.Buf*, SubData*, IntPtr*, int>)Fn(dev, 3))(
            dev, &d, initData != null ? &sd : null, &p), "CreateBuffer");
        return p;
    }

    void ReleaseDeviceResources()
    {
        ClearModels();
        foreach (var t in targets) FreeTarget(t);
        targets.Clear();
        Renderer.Release(ref cbParams); Renderer.Release(ref cbSkin); Renderer.Release(ref cbPart);
        Renderer.Release(ref sampClamp); Renderer.Release(ref sampBorder);
        Renderer.Release(ref rastState); Renderer.Release(ref depthState); Renderer.Release(ref inputLayout);
        Renderer.Release(ref vsPack); Renderer.Release(ref psPack); Renderer.Release(ref vsQuad); Renderer.Release(ref psOutline);
        deviceGen = -1;
    }

    public void ClearModels()
    {
        lock (Renderer.Shared)
        {
            current?.Dispose(); current = null;
            previous?.Dispose(); previous = null;
        }
    }

    ModelAssets LoadAssets(CharacterPack pack, int number)
    {
        if (current != null && current.packRoot == pack.Root && current.rig.Number == number) return current;
        if (previous != null && previous.packRoot == pack.Root && previous.rig.Number == number)
        {
            var hit = previous; previous = current; current = hit;
            return hit;
        }
        var ch = pack.ById[number];
        var (rig, mesh) = PackRig.Load(ch.Directory, number);
        var assets = new ModelAssets { packRoot = pack.Root, rig = rig };
        IntPtr dev = Renderer.Shared.dev, ctx = Renderer.Shared.ctx;
        try
        {
            int vertBytes = rig.Vertices * 64;
            int idxBytes = mesh.Length - vertBytes;
            fixed (byte* pMesh = mesh)
            {
                assets.vb = MakeBuffer(dev, vertBytes, 1, pMesh);            // D3D11_BIND_VERTEX_BUFFER = 1
                assets.ib = MakeBuffer(dev, idxBytes, 2, pMesh + vertBytes); // D3D11_BIND_INDEX_BUFFER = 2
            }
            string[] names = { "body", "eye", "mouth", "eye_mask" };
            for (int i = 0; i < 4; i++)
                LoadTexture(dev, ctx, ch.ImagePath(names[i]), out assets.tex[i], out assets.srv[i]);
        }
        catch { assets.Dispose(); throw; }
        previous?.Dispose();
        previous = current;
        current = assets;
        return assets;
    }

    static void LoadTexture(IntPtr dev, IntPtr ctx, string path, out IntPtr tex, out IntPtr srv)
    {
        tex = IntPtr.Zero; srv = IntPtr.Zero;
        using (var src = new Bitmap(path))
        using (var bmp = src.PixelFormat == PixelFormat.Format32bppArgb ? null : new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
        {
            var use = bmp ?? src;
            if (bmp != null) using (var g = Graphics.FromImage(bmp)) g.DrawImage(src, 0, 0, src.Width, src.Height);
            var bd = use.LockBits(new Rectangle(0, 0, use.Width, use.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                // MipLevels=0 with RENDER_TARGET | SHADER_RESOURCE + GENERATE_MIPS
                var td = new Renderer.Tex2D { w = use.Width, h = use.Height, mips = 0, array = 1, format = 87, sampleCount = 1, bind = 0x28, misc = 1 };
                IntPtr t, s;
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, Renderer.Tex2D*, IntPtr, IntPtr*, int>)Fn(dev, 5))(dev, &td, IntPtr.Zero, &t), "CreateTexture2D");
                tex = t;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, IntPtr, uint, uint, void>)Fn(ctx, 48))(
                    ctx, tex, 0, IntPtr.Zero, bd.Scan0, (uint)bd.Stride, 0);
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 7))(dev, tex, IntPtr.Zero, &s), "CreateSRV");
                srv = s;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)Fn(ctx, 54))(ctx, srv); // GenerateMips
            }
            finally { use.UnlockBits(bd); }
        }
    }

    static void FreeTarget(Target t)
    {
        Renderer.Release(ref t.msaaRtv); Renderer.Release(ref t.msaaColor);
        Renderer.Release(ref t.dsv); Renderer.Release(ref t.depthTex);
        Renderer.Release(ref t.resolvedSrv); Renderer.Release(ref t.resolvedRtv); Renderer.Release(ref t.resolvedTex);
        Renderer.Release(ref t.outRtv); Renderer.Release(ref t.outTex); Renderer.Release(ref t.staging);
    }

    Target For(int w, int h)
    {
        var t = targets.Find(x => x.w == w && x.h == h);
        if (t == null)
        {
            if (targets.Count >= 6) { targets.Sort((a, b) => a.used.CompareTo(b.used)); FreeTarget(targets[0]); targets.RemoveAt(0); }
            t = new Target { w = w, h = h };
            IntPtr dev = Renderer.Shared.dev, p;
            var makeTex = (delegate* unmanaged[Stdcall]<IntPtr, Renderer.Tex2D*, IntPtr, IntPtr*, int>)Fn(dev, 5);
            var makeRtv = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 9);
            var makeDsv = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 10);
            var makeSrv = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 7);

            try
            {
                // Resolved Pass 1 color texture (BGRA8, RTV + SRV)
                var td = new Renderer.Tex2D { w = w, h = h, mips = 1, array = 1, format = 87, sampleCount = 1, bind = 0x28 };
                Ok(makeTex(dev, &td, IntPtr.Zero, &p), "ResolvedTex"); t.resolvedTex = p;
                Ok(makeRtv(dev, t.resolvedTex, IntPtr.Zero, &p), "ResolvedRtv"); t.resolvedRtv = p;
                Ok(makeSrv(dev, t.resolvedTex, IntPtr.Zero, &p), "ResolvedSrv"); t.resolvedSrv = p;

                if (msaaSamples > 1)
                {
                    var md = new Renderer.Tex2D { w = w, h = h, mips = 1, array = 1, format = 87, sampleCount = msaaSamples, bind = 0x20 };
                    Ok(makeTex(dev, &md, IntPtr.Zero, &p), "MsaaColor"); t.msaaColor = p;
                    Ok(makeRtv(dev, t.msaaColor, IntPtr.Zero, &p), "MsaaRtv"); t.msaaRtv = p;
                }

                var dd = new Renderer.Tex2D { w = w, h = h, mips = 1, array = 1, format = 40, sampleCount = msaaSamples, bind = 0x40 };
                Ok(makeTex(dev, &dd, IntPtr.Zero, &p), "DepthTex"); t.depthTex = p;
                Ok(makeDsv(dev, t.depthTex, IntPtr.Zero, &p), "DSV"); t.dsv = p;

                var od = new Renderer.Tex2D { w = w, h = h, mips = 1, array = 1, format = 87, sampleCount = 1, bind = 0x20 };
                Ok(makeTex(dev, &od, IntPtr.Zero, &p), "OutTex"); t.outTex = p;
                Ok(makeRtv(dev, t.outTex, IntPtr.Zero, &p), "OutRtv"); t.outRtv = p;

                var sd = new Renderer.Tex2D { w = w, h = h, mips = 1, array = 1, format = 87, sampleCount = 1, usage = 3, bind = 0, cpu = 0x20000 };
                Ok(makeTex(dev, &sd, IntPtr.Zero, &p), "StagingTex"); t.staging = p;
            }
            catch { FreeTarget(t); throw; }
            targets.Add(t);
        }
        t.used = ++clock;
        return t;
    }

    public PackRig RigFor(CharacterPack pack, int number)
    {
        lock (Renderer.Shared)
        {
            EnsureDevice();
            return LoadAssets(pack, number).rig;
        }
    }

    public void Draw(PackFrame f, Style style, CharacterPack pack, Surface to, RectangleF crop, float shadow = 1f)
    {
        lock (Renderer.Shared)
        {
            if (!TryDraw(f, style, pack, to, crop, shadow))
            {
                Renderer.Shared.Reset();
                if (!TryDraw(f, style, pack, to, crop, shadow))
                    throw new InvalidOperationException("The graphics driver stopped responding");
            }
        }
    }

    bool TryDraw(PackFrame f, Style style, CharacterPack pack, Surface to, RectangleF crop, float shadow)
    {
        EnsureDevice();
        var model = LoadAssets(pack, style.CharacterId);
        var rig = model.rig;
        Target t;
        try { t = For(to.w, to.h); } catch (InvalidOperationException) { return false; }

        IntPtr ctx = Renderer.Shared.ctx;
        V2 face = PackExpressions.Tile(style.PackExpr) ?? f.Face;
        V4 edgeCol = Style.Vec(style.outline);
        edgeCol.w = style.outlineWidth;
        var p = new Params
        {
            view = f.View,
            crop = new V4(crop.X, crop.Y, crop.Width, crop.Height),
            info = new V4(PackMotion.Scale, face.x, face.y, 0.19f * shadow),
            edge = edgeCol,
            misc = new V4(Rig.OriginX, Rig.OriginY, f.Lift, to.w)
        };

        int jCount = Math.Min(1024, f.Palette.Length);
        Array.Copy(f.Palette, skinScratch, jCount);

        var update = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, void*, uint, uint, void>)Fn(ctx, 48);
        var setRtvs = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, void>)Fn(ctx, 33);
        var setView = (delegate* unmanaged[Stdcall]<IntPtr, uint, Renderer.Viewport*, void>)Fn(ctx, 44);
        var setTopo = (delegate* unmanaged[Stdcall]<IntPtr, int, void>)Fn(ctx, 24);
        var setVS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, void>)Fn(ctx, 11);
        var setPS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, void>)Fn(ctx, 9);
        var setVSCb = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, void>)Fn(ctx, 7);
        var setPSCb = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, void>)Fn(ctx, 16);
        var setPSSrv = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, void>)Fn(ctx, 8);
        var setPSSamp = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, void>)Fn(ctx, 10);
        var setIL = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)Fn(ctx, 17);
        var setVB = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, uint*, uint*, void>)Fn(ctx, 18);
        var setIB = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, uint, void>)Fn(ctx, 19);
        var setDS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Fn(ctx, 36);
        var setRS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)Fn(ctx, 43);
        var setBS = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float*, uint, void>)Fn(ctx, 35);
        var clearRtv = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float*, void>)Fn(ctx, 50);
        var clearDsv = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, float, byte, void>)Fn(ctx, 53);
        var drawIdx = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int, void>)Fn(ctx, 12);
        var draw = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, void>)Fn(ctx, 13);

        IntPtr* nullSrvs = stackalloc IntPtr[2]; nullSrvs[0] = IntPtr.Zero; nullSrvs[1] = IntPtr.Zero;
        try
        {
            update(ctx, cbParams, 0, IntPtr.Zero, &p, 0, 0);
            fixed (SkinMat* pSkin = skinScratch) update(ctx, cbSkin, 0, IntPtr.Zero, pSkin, 0, 0);

            // Clear SRVs first to avoid hazard if resolvedTex was bound previously
            setPSSrv(ctx, 0, 2, nullSrvs);

            // ---- Pass 1: 3D Skinned Mesh
            IntPtr pass1Rtv = msaaSamples > 1 ? t.msaaRtv : t.resolvedRtv;
            float* zero4 = stackalloc float[4]; zero4[0] = zero4[1] = zero4[2] = zero4[3] = 0;
            clearRtv(ctx, pass1Rtv, zero4);
            clearDsv(ctx, t.dsv, 1, 1.0f, 0);

            var vp = new Renderer.Viewport { w = to.w, h = to.h, max = 1f };
            setRtvs(ctx, 1, &pass1Rtv, t.dsv);
            setView(ctx, 1, &vp);
            setBS(ctx, IntPtr.Zero, null, 0xFFFFFFFF);
            setDS(ctx, depthState, 0);
            setRS(ctx, rastState);
            setTopo(ctx, 4); // TRIANGLELIST
            setIL(ctx, inputLayout);
            IntPtr vb = model.vb; uint stride = 64, offset = 0;
            setVB(ctx, 0, 1, &vb, &stride, &offset);
            setIB(ctx, model.ib, 57, 0); // DXGI_FORMAT_R16_UINT = 57
            setVS(ctx, vsPack, IntPtr.Zero, 0);
            setPS(ctx, psPack, IntPtr.Zero, 0);

            IntPtr* vsCbs = stackalloc IntPtr[2]; vsCbs[0] = cbParams; vsCbs[1] = cbSkin;
            setVSCb(ctx, 0, 2, vsCbs);
            IntPtr* psCbs = stackalloc IntPtr[3]; psCbs[0] = cbParams; psCbs[1] = IntPtr.Zero; psCbs[2] = cbPart;
            setPSCb(ctx, 0, 3, psCbs);
            IntPtr* samps = stackalloc IntPtr[2]; samps[0] = sampClamp; samps[1] = sampBorder;
            setPSSamp(ctx, 0, 2, samps);

            uint indexStart = 0;
            IntPtr* srvs = stackalloc IntPtr[2]; srvs[1] = model.srv[3]; // eye_mask at t1
            uint* partBuf = stackalloc uint[4]; partBuf[1] = partBuf[2] = partBuf[3] = 0;
            for (int i = 0; i < 3; i++)
            {
                partBuf[0] = (uint)i;
                update(ctx, cbPart, 0, IntPtr.Zero, partBuf, 0, 0);
                srvs[0] = model.srv[i];
                setPSSrv(ctx, 0, 2, srvs);
                drawIdx(ctx, (uint)rig.Counts[i], indexStart, 0);
                indexStart += (uint)rig.Counts[i];
            }

            if (msaaSamples > 1)
            {
                IntPtr none = IntPtr.Zero;
                setRtvs(ctx, 1, &none, IntPtr.Zero);
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, uint, int, void>)Fn(ctx, 57))(
                    ctx, t.resolvedTex, 0, t.msaaColor, 0, 87);
            }

            // ---- Pass 2: Outline + Ground Shadow
            IntPtr outRtv = t.outRtv;
            setRtvs(ctx, 1, &outRtv, IntPtr.Zero);
            setDS(ctx, IntPtr.Zero, 0);
            setIL(ctx, IntPtr.Zero);
            setVS(ctx, vsQuad, IntPtr.Zero, 0);
            setPS(ctx, psOutline, IntPtr.Zero, 0);
            srvs[0] = t.resolvedSrv; srvs[1] = IntPtr.Zero;
            setPSSrv(ctx, 0, 2, srvs);
            draw(ctx, 3, 0);

            // Readback to DIB Surface
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Fn(ctx, 47))(ctx, t.staging, t.outTex);
            Renderer.Mapped m;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, Renderer.Mapped*, int>)Fn(ctx, 14))(ctx, t.staging, 0, 1, 0, &m) < 0)
                return false;
            for (int y = 0; y < to.h; y++)
                System.Buffer.MemoryCopy((byte*)m.data + y * m.row, (byte*)to.bits + y * to.w * 4, to.w * 4, to.w * 4);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Fn(ctx, 15))(ctx, t.staging, 0);
            return true;
        }
        finally
        {
            // Restore clean default state so Renderer.Shared (cat SDF) is never polluted.
            setPSSrv(ctx, 0, 2, nullSrvs);
            IntPtr none = IntPtr.Zero;
            setRtvs(ctx, 1, &none, IntPtr.Zero);
            setDS(ctx, IntPtr.Zero, 0);
            setRS(ctx, IntPtr.Zero);
            setIL(ctx, IntPtr.Zero);
            setIB(ctx, IntPtr.Zero, 0, 0);
        }
    }
}
