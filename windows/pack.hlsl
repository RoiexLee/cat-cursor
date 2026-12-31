// 3D skinned character shader + cartoon outline/shadow pass for Character Pack v1.
struct SkinMat { float4 r0, r1, r2; };

cbuffer ParamsCB : register(b0)
{
    float4 view;   // cos(yaw), sin(yaw), cos(tilt), sin(tilt)
    float4 crop;   // minX, minY, width, height (canvas units, y-up)
    float4 info;   // scale, eyeTile, mouthTile, shadowAlpha
    float4 edge;   // outlineRGB, outlineWidth
    float4 misc;   // originX, originY, lift, targetWidthPx
};

cbuffer SkinCB : register(b1)
{
    SkinMat skin[1024];
};

cbuffer PartCB : register(b2)
{
    uint4 partInfo; // x = 0 body, 1 eye, 2 mouth
};

struct VSIn
{
    float4 pu     : TEXCOORD0;
    float4 nv     : TEXCOORD1;
    float4 weight : TEXCOORD2;
    uint4  joints : BLENDINDICES0;
};

struct VSOut
{
    float4 pos : SV_Position;
    float3 n   : TEXCOORD0;
    float2 uv  : TEXCOORD1;
};

VSOut packVS(VSIn v)
{
    SkinMat m;
    SkinMat m0 = skin[v.joints.x], m1 = skin[v.joints.y], m2 = skin[v.joints.z], m3 = skin[v.joints.w];
    m.r0 = m0.r0 * v.weight.x + m1.r0 * v.weight.y + m2.r0 * v.weight.z + m3.r0 * v.weight.w;
    m.r1 = m0.r1 * v.weight.x + m1.r1 * v.weight.y + m2.r1 * v.weight.z + m3.r1 * v.weight.w;
    m.r2 = m0.r2 * v.weight.x + m1.r2 * v.weight.y + m2.r2 * v.weight.z + m3.r2 * v.weight.w;

    float4 p4 = float4(v.pu.xyz, 1.0);
    float4 n4 = float4(v.nv.xyz, 0.0);
    float3 a = float3(dot(p4, m.r0), dot(p4, m.r1), dot(p4, m.r2));
    float3 n = float3(dot(n4, m.r0), dot(n4, m.r1), dot(n4, m.r2));

    float c = view.x, s = view.y, ct = view.z, st = view.w;
    float z = a.x * s + a.z * c;
    float nz = n.x * s + n.z * c;
    float2 q = float2(a.z * s - a.x * c, a.y * ct - z * st) * info.x + misc.xy;
    float2 ndc = (q - crop.xy) / crop.zw * 2.0 - 1.0;

    VSOut o;
    o.pos = float4(ndc, 0.5 - (a.y * st + z * ct) * 0.56, 1.0);
    o.n = float3(n.z * s - n.x * c, n.y * ct - nz * st, n.y * st + nz * ct);
    o.uv = float2(v.pu.w, v.nv.w);
    return o;
}

Texture2D colorTex : register(t0);
Texture2D maskTex  : register(t1);
SamplerState clampSamp : register(s0);

float4 packFS(VSOut i) : SV_Target
{
    uint part = partInfo.x;
    float2 uv = i.uv;
    if (part != 0)
    {
        uint tile = (uint)(part == 1 ? info.y : info.z);
        uv += float2((float)(tile % 4), (float)(tile / 4)) / float2(4.0, part == 1 ? 8.0 : 4.0);
    }
    float3 albedo = colorTex.Sample(clampSamp, uv).rgb;
    float3 n = normalize(i.n);
    if (part == 1) albedo *= 1.0 - 0.035 * maskTex.Sample(clampSamp, uv).r;
    if (part != 0) return float4(albedo, 1.0);

    float light = dot(n, normalize(float3(-0.38, 0.72, 0.61)));
    float shade = 1.0 - smoothstep(-0.28, 0.04, light);
    float3 rgb = albedo * lerp(float3(1.0, 1.0, 1.0), float3(0.91, 0.845, 0.885), shade);
    rgb *= 1.0 - 0.11 * (1.0 - smoothstep(0.0, 0.3, abs(n.z)));
    rgb += 0.055 * float3(1.0, 0.87, 0.84) * smoothstep(0.79, 1.0, light);
    return float4(rgb, 1.0);
}

struct QuadOut
{
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};

QuadOut quadVS(uint id : SV_VertexID)
{
    float2 uv = float2((id << 1) & 2, id & 2);
    QuadOut o;
    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    o.uv = uv;
    return o;
}

Texture2D canvasTex : register(t0);
SamplerState borderSamp : register(s1);

float4 outlineFS(QuadOut f) : SV_Target
{
    float4 pix = canvasTex.Sample(borderSamp, f.uv);
    float2 pos = crop.xy + float2(f.uv.x, 1.0 - f.uv.y) * crop.zw - misc.xy;
    float2 rad = float2(24.0, 5.8) * (1.0 - misc.z * 1.45);
    float2 q = (pos - float2(1.5, -0.2)) / rad;
    float shadow = (1.0 - smoothstep(0.4, 1.35, dot(q, q))) * info.w * (1.0 - misc.z * 3.0);
    shadow = max(0.0, shadow);
    float4 below = float4(0.16, 0.07, 0.17, 1.0) * shadow;

    if (edge.a > 0.0 && pix.a < 1.0)
    {
        float a = 0.0;
        int taps = clamp((int)ceil(edge.a * misc.w / crop.z * 3.0), 12, 96);
        [loop] for (int i = 0; i < taps; ++i)
        {
            float phi = (float)i * 6.283185307 / (float)taps;
            float2 offset = float2(cos(phi), sin(phi)) * edge.a / crop.zw;
            a = max(a, canvasTex.Sample(borderSamp, f.uv + offset).a);
            a = max(a, canvasTex.Sample(borderSamp, f.uv + 0.5 * offset).a);
        }
        below = lerp(below, float4(edge.rgb, 1.0), a);
    }
    return pix + (1.0 - pix.a) * below;
}
