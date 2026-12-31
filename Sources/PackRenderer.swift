import AppKit
import MetalKit
import simd

private let packShader = """
#include <metal_stdlib>
using namespace metal;
struct Vertex { float4 pu, nv, weight; uint4 joints; };
struct Params { float4 view, crop, info, edge, misc; };
struct Out { float4 pos [[position]]; float3 n; float2 uv; float height; };
vertex Out packVS(uint i [[vertex_id]], device const Vertex *vertices [[buffer(0)]],
                  constant float3x4 *skin [[buffer(1)]], constant Params &p [[buffer(2)]]) {
    Vertex v = vertices[i];
    float3x4 m = skin[v.joints.x] * v.weight.x + skin[v.joints.y] * v.weight.y +
                 skin[v.joints.z] * v.weight.z + skin[v.joints.w] * v.weight.w;
    float3 a = float4(v.pu.xyz, 1) * m, n = float4(v.nv.xyz, 0) * m;
    float c = p.view.x, s = p.view.y, ct = p.view.z, st = p.view.w;
    float z = a.x * s + a.z * c, nz = n.x * s + n.z * c;
    float2 q = float2(a.z * s - a.x * c, a.y * ct - z * st) * p.info.x + p.misc.xy;
    float2 ndc = (q - p.crop.xy) / p.crop.zw * 2.0 - 1.0;
    return { float4(ndc, 0.5 - (a.y * st + z * ct) * 0.56, 1),
             float3(n.z * s - n.x * c, n.y * ct - nz * st, n.y * st + nz * ct), float2(v.pu.w, v.nv.w), v.pu.y };
}
fragment float4 packFS(Out in [[stage_in]], constant Params &p [[buffer(0)]],
                       constant uint &part [[buffer(1)]], texture2d<float> color [[texture(0)]],
                       texture2d<float> mask [[texture(1)]]) {
    constexpr sampler sm(filter::linear, mip_filter::linear, address::clamp_to_edge);
    float2 uv = in.uv;
    if (part != 0) {
        uint tile = uint(part == 1 ? p.info.y : p.info.z);
        uv += float2(tile % 4, tile / 4) / float2(4, part == 1 ? 8 : 4);
    }
    float3 albedo = color.sample(sm, uv).rgb;
    float3 n = normalize(in.n);
    if (part == 1) albedo *= 1.0 - 0.035 * mask.sample(sm, uv).r;
    if (part != 0) return float4(albedo, 1);
    float light = dot(n, normalize(float3(-0.38, 0.72, 0.61)));
    float shade = 1.0 - smoothstep(-0.28, 0.04, light);
    float3 rgb = albedo * mix(float3(1), float3(0.91, 0.845, 0.885), shade);
    rgb *= 1.0 - 0.11 * (1.0 - smoothstep(0.0, 0.3, abs(n.z)));
    rgb += 0.055 * float3(1, 0.87, 0.84) * smoothstep(0.79, 1.0, light);
    return float4(rgb, 1);
}
struct Screen { float4 pos [[position]]; float2 uv; };
vertex Screen quadVS(uint id [[vertex_id]]) {
    float2 uv = float2((id << 1) & 2, id & 2);
    return { float4(uv * float2(2, -2) + float2(-1, 1), 0, 1), uv };
}
fragment float4 outlineFS(Screen f [[stage_in]], constant Params &p [[buffer(0)]],
                          texture2d<float> canvas [[texture(0)]]) {
    constexpr sampler sm(filter::linear, address::clamp_to_zero);
    float4 pix = canvas.sample(sm, f.uv);
    float2 pos = p.crop.xy + float2(f.uv.x, 1 - f.uv.y) * p.crop.zw - p.misc.xy;
    float2 rad = float2(24, 5.8) * (1 - p.misc.z * 1.45);
    float2 q = (pos - float2(1.5, -0.2)) / rad;
    float shadow = max(0.0, (1 - smoothstep(0.4, 1.35, dot(q, q))) * p.info.w * (1 - p.misc.z * 3.0));
    float4 below = float4(0.16, 0.07, 0.17, 1) * shadow;
    if (p.edge.a > 0 && pix.a < 1) {
        float a = 0;
        int taps = clamp(int(ceil(p.edge.a * canvas.get_width() / p.crop.z * 3)), 12, 96);
        for (int i = 0; i < taps; ++i) {
            float phi = i * 6.283185307 / float(taps);
            float2 offset = float2(cos(phi), sin(phi)) * p.edge.a / p.crop.zw;
            a = max(a, canvas.sample(sm, f.uv + offset).a);
            a = max(a, canvas.sample(sm, f.uv + 0.5 * offset).a);
        }
        below = mix(below, float4(p.edge.rgb, 1), a);
    }
    return pix + (1 - pix.a) * below;
}
"""

/// Metal 2-pass skinned mesh + cartoon outline/shadow renderer for Character Pack v1.
final class PackRenderer {
    static let shared: PackRenderer = {
        do { return try PackRenderer() }
        catch { fatalError("PackRenderer: \(error)") }
    }()

    private let device: MTLDevice, queue: MTLCommandQueue
    private let pipeline: MTLRenderPipelineState, outline: MTLRenderPipelineState
    private let depthState: MTLDepthStencilState
    private let samples: Int

    private struct Params {
        var view, crop, info, edge, misc: SIMD4<Float>
    }
    final class Surface {
        fileprivate var color: MTLTexture?, depth: MTLTexture?, resolved: MTLTexture?
    }
    private let still = Surface()

    private final class Assets {
        let packRoot: URL
        let rig: PackRig, mesh: MTLBuffer, textures: [MTLTexture]
        init(_ number: Int, in pack: CharacterPack, device: MTLDevice) throws {
            guard let ch = pack.byID[number] else { throw PackError("Unknown pack character \(number)") }
            let url = ch.directory(in: pack)
            let (rig, data) = try PackRig.load(url, number: number)
            self.packRoot = pack.root
            self.rig = rig
            mesh = data.withUnsafeBytes { device.makeBuffer(bytes: $0.baseAddress!, length: $0.count, options: .storageModeShared)! }
            let loader = MTKTextureLoader(device: device)
            textures = try ["body", "eye", "mouth", "eye_mask"].map {
                try loader.newTexture(URL: url.appendingPathComponent($0 + ".png"),
                                      options: [.SRGB: false, .generateMipmaps: true, .origin: MTKTextureLoader.Origin.topLeft])
            }
        }
    }

    private var current: Assets?, previous: Assets?

    func clearModels() {
        current = nil; previous = nil
    }

    private func assets(_ number: Int, in pack: CharacterPack) -> Assets? {
        if let current, current.packRoot == pack.root, current.rig.number == number { return current }
        if let old = previous, old.packRoot == pack.root, old.rig.number == number {
            previous = current; current = old
            return old
        }
        do {
            let next = try Assets(number, in: pack, device: device)
            previous = current; current = next
            return next
        } catch {
            NSLog("Pack model %ld failed: %@", number, error.localizedDescription)
            return nil
        }
    }

    func rig(for number: Int, in pack: CharacterPack) -> PackRig? {
        assets(number, in: pack)?.rig
    }

    private init() throws {
        let d = Renderer.shared.device
        device = d; queue = d.makeCommandQueue()!
        samples = d.supportsTextureSampleCount(4) ? 4 : 1
        let lib = try d.makeLibrary(source: packShader, options: nil)
        let desc = MTLRenderPipelineDescriptor()
        desc.colorAttachments[0].pixelFormat = .bgra8Unorm
        desc.vertexFunction = lib.makeFunction(name: "quadVS")
        desc.fragmentFunction = lib.makeFunction(name: "outlineFS")
        outline = try d.makeRenderPipelineState(descriptor: desc)

        desc.vertexFunction = lib.makeFunction(name: "packVS")
        desc.fragmentFunction = lib.makeFunction(name: "packFS")
        desc.depthAttachmentPixelFormat = .depth32Float
        desc.rasterSampleCount = samples
        pipeline = try d.makeRenderPipelineState(descriptor: desc)

        let depth = MTLDepthStencilDescriptor()
        depth.depthCompareFunction = .lessEqual; depth.isDepthWriteEnabled = true
        depthState = d.makeDepthStencilState(descriptor: depth)!
    }

    private func target(_ w: Int, _ h: Int, _ format: MTLPixelFormat, multi: Bool = false, read: Bool = false) -> MTLTexture {
        let td = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: format, width: w, height: h, mipmapped: false)
        td.storageMode = read ? (device.hasUnifiedMemory ? .shared : .managed) : .private
        td.usage = multi ? [.renderTarget] : [.renderTarget, .shaderRead]
        if multi { td.textureType = .type2DMultisample; td.sampleCount = samples }
        return device.makeTexture(descriptor: td)!
    }

    private func encode(_ f: PackFrame, _ style: Style, _ pack: CharacterPack, _ s: Surface, _ dest: MTLTexture, _ crop: CGRect, _ shadow: Float) -> MTLCommandBuffer? {
        guard let model = assets(style.characterID, in: pack) else { return nil }
        let rig = model.rig, mesh = model.mesh, textures = model.textures
        guard f.number == rig.number && f.palette.count == rig.joints.count else { return nil }
        let w = dest.width, h = dest.height
        if s.resolved?.width != w || s.resolved?.height != h {
            s.color = samples > 1 ? target(w, h, .bgra8Unorm, multi: true) : nil
            s.depth = target(w, h, .depth32Float, multi: samples > 1)
            s.resolved = target(w, h, .bgra8Unorm)
        }
        guard let resolved = s.resolved, let depthTex = s.depth, let cb = queue.makeCommandBuffer() else { return nil }
        let rp = MTLRenderPassDescriptor()
        if samples > 1, let colorTex = s.color {
            rp.colorAttachments[0].texture = colorTex
            rp.colorAttachments[0].storeAction = .multisampleResolve
            rp.colorAttachments[0].resolveTexture = resolved
        } else {
            rp.colorAttachments[0].texture = resolved
            rp.colorAttachments[0].storeAction = .store
        }
        rp.colorAttachments[0].clearColor = MTLClearColorMake(0, 0, 0, 0)
        rp.colorAttachments[0].loadAction = .clear
        rp.depthAttachment.texture = depthTex; rp.depthAttachment.loadAction = .clear
        rp.depthAttachment.storeAction = .dontCare; rp.depthAttachment.clearDepth = 1

        let face = style.packExpression.tile ?? f.face
        var edgeColor = NSColor(hex: style.outline).rgba
        edgeColor.w = style.outlineWidth
        var p = Params(view: f.view,
                       crop: SIMD4(Float(crop.minX), Float(crop.minY), Float(crop.width), Float(crop.height)),
                       info: SIMD4(PackMotion.scale, face.x, face.y, 0.19 * shadow),
                       edge: edgeColor,
                       misc: SIMD4(originU.x, originU.y, f.lift, 0))
        let len = MemoryLayout<Params>.stride
        guard let e = cb.makeRenderCommandEncoder(descriptor: rp) else { return nil }
        e.setRenderPipelineState(pipeline); e.setDepthStencilState(depthState)
        e.setVertexBuffer(mesh, offset: 0, index: 0)
        f.palette.withUnsafeBytes { raw in
            if raw.count <= 4096 { e.setVertexBytes(raw.baseAddress!, length: raw.count, index: 1) }
            else if let buffer = device.makeBuffer(bytes: raw.baseAddress!, length: raw.count, options: .storageModeShared) {
                e.setVertexBuffer(buffer, offset: 0, index: 1)
            }
        }
        e.setVertexBytes(&p, length: len, index: 2); e.setFragmentBytes(&p, length: len, index: 0)
        e.setFragmentTexture(textures[3], index: 1)
        var start = rig.vertices * 64
        for (i, n) in rig.counts.enumerated() {
            var part = UInt32(i)
            e.setFragmentBytes(&part, length: 4, index: 1)
            e.setFragmentTexture(textures[i], index: 0)
            e.drawIndexedPrimitives(type: .triangle, indexCount: n, indexType: .uint16, indexBuffer: mesh, indexBufferOffset: start)
            start += n * 2
        }
        e.endEncoding()

        let out = MTLRenderPassDescriptor()
        out.colorAttachments[0].texture = dest
        out.colorAttachments[0].loadAction = .dontCare; out.colorAttachments[0].storeAction = .store
        guard let pass = cb.makeRenderCommandEncoder(descriptor: out) else { return nil }
        pass.setRenderPipelineState(outline)
        pass.setFragmentBytes(&p, length: len, index: 0); pass.setFragmentTexture(resolved, index: 0)
        pass.drawPrimitives(type: .triangle, vertexStart: 0, vertexCount: 3)
        pass.endEncoding()
        return cb
    }

    func draw(_ f: PackFrame, _ s: Style, _ pack: CharacterPack, _ surface: Surface, in layer: CAMetalLayer) {
        guard layer.drawableSize.width > 1, let dr = layer.nextDrawable(),
              let cb = encode(f, s, pack, surface, dr.texture, CGRect(x: 0, y: 0, width: CGFloat(canvasW), height: CGFloat(canvasH)), 1) else { return }
        cb.present(dr); cb.commit()
    }

    func image(_ f: PackFrame, _ s: Style, _ pack: CharacterPack, crop: CGRect, scale: CGFloat, shadow: Float) -> CGImage? {
        let w = max(1, Int(crop.width * scale)), h = max(1, Int(crop.height * scale))
        let tex = target(w, h, .bgra8Unorm, read: true)
        guard let cb = encode(f, s, pack, still, tex, crop, shadow) else { return nil }
        if tex.storageMode == .managed, let b = cb.makeBlitCommandEncoder() { b.synchronize(resource: tex); b.endEncoding() }
        cb.commit(); cb.waitUntilCompleted()
        if let error = cb.error { NSLog("PackRenderer draw error: %@", error.localizedDescription); return nil }
        var data = Data(count: w * h * 4)
        data.withUnsafeMutableBytes { tex.getBytes($0.baseAddress!, bytesPerRow: w * 4, from: MTLRegionMake2D(0, 0, w, h), mipmapLevel: 0) }
        guard let provider = CGDataProvider(data: data as CFData) else { return nil }
        return CGImage(width: w, height: h, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: w * 4,
                       space: CGColorSpace(name: CGColorSpace.sRGB)!,
                       bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue),
                       provider: provider, decode: nil, shouldInterpolate: true, intent: .defaultIntent)
    }
}
