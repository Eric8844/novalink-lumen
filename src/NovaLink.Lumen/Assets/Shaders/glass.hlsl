// Lens design system glass, ported from
// https://github.com/ruiqichenbiec/design-systems (MIT)
// lens/lab/design-system/internal/renderer.js
//
// Compile with Windows SDK fxc.exe:
//   fxc glass.hlsl /nologo /T lib_4_0_level_9_3_ps_only /D D2D_FUNCTION /D D2D_ENTRY=main /Fl glass.fxlib /I "%WindowsSdkDir%\Include\%WindowsSDKVersion%\um"
//   fxc glass.hlsl /nologo /T ps_4_0_level_9_3 /D D2D_FULL_SHADER /D D2D_ENTRY=main /E main /setprivate glass.fxlib /Fo:glass.bin /I "%WindowsSdkDir%\Include\%WindowsSDKVersion%\um"

#define D2D_INPUT_COUNT 1
#define D2D_INPUT0_COMPLEX
#define D2D_REQUIRES_SCENE_POSITION
#include "d2d1effecthelpers.hlsli"

#define MAX_CARDS 32

float4 uRects[MAX_CARDS];   // xy = top-left, zw = size (scene pixels)
float4 uMeta[MAX_CARDS];    // x = corner radius, y = strength, z = hover, w = unused
float4 uConfig;             // x = card count, y = refraction, z = blur, w = dispersion
float4 uView;               // x = pixel scale, y = tint, z = dark, w = unused
float4 uPointer;            // xy = pointer (scene pixels), z = pressure, w = energy

float roundedBox(float2 p, float2 b, float r) {
    float2 q = abs(p) - b + r;
    return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
}

float3 sampleScene(float2 px) {
    return D2DSampleInputAtPosition(0, px).rgb;
}

float3 blurred(float2 px, float blur) {
    float3 c = sampleScene(px) * 0.24;
    c += sampleScene(px + float2(blur, 0.0)) * 0.12;
    c += sampleScene(px - float2(blur, 0.0)) * 0.12;
    c += sampleScene(px + float2(0.0, blur)) * 0.12;
    c += sampleScene(px - float2(0.0, blur)) * 0.12;
    c += sampleScene(px + float2(blur, blur) * 0.707) * 0.07;
    c += sampleScene(px - float2(blur, blur) * 0.707) * 0.07;
    c += sampleScene(px + float2(blur, -blur) * 0.707) * 0.07;
    c += sampleScene(px + float2(-blur, blur) * 0.707) * 0.07;
    return c;
}

float cardDistance(float2 px, int i) {
    float4 box = uRects[i];
    float2 center = box.xy + box.zw * 0.5;
    float2 halfSize = box.zw * 0.5;
    float radius = min(uMeta[i].x, min(halfSize.x, halfSize.y));
    return roundedBox(px - center, halfSize, radius);
}

D2D_PS_ENTRY(main) {
    float2 px = D2DGetScenePosition().xy;
    float scale = max(uView.x, 0.001);
    float pressure = uPointer.z;
    float energy = uPointer.w;
    int count = (int)clamp(uConfig.x, 0.0, (float)MAX_CARDS);

    // Pick the innermost glass card containing this pixel; outside every card,
    // fall back to the nearest card so its soft shadow can still be drawn.
    int best = -1;
    float bestArea = 1e9;
    float bestDistance = 1e9;
    for (int i = 0; i < count; i++) {
        float d = cardDistance(px, i);
        float area = uRects[i].z * uRects[i].w;
        if (d < 0.0) {
            if (area < bestArea) { bestArea = area; best = i; }
        } else if (best < 0 && d < bestDistance) {
            bestDistance = d;
            best = i;
        }
    }

    float3 base = sampleScene(px);
    if (best < 0) return float4(base, 1.0);

    float2 b = uRects[best].zw * 0.5;
    float2 center = uRects[best].xy + b;
    float2 p = px - center;
    float radius = min(uMeta[best].x, min(b.x, b.y));
    float d = roundedBox(p, b, radius);
    if (d > 28.0 * scale) return float4(base, 1.0);

    float strength = uMeta[best].y;
    float hover = uMeta[best].z;
    float shadowD = roundedBox(p + float2(0.0, (5.0 + pressure * 3.0) * scale), b, radius);
    float shadow = exp(-max(shadowD, 0.0) / ((7.0 + pressure * 2.0) * scale)) * 0.078;
    base *= 1.0 - shadow * smoothstep(-0.5 * scale, 1.5 * scale, d);
    if (d > 1.5 * scale) return float4(base, 1.0);

    // Signed-distance normal. The same silhouette drives refraction and specular light.
    float e = 0.7 * scale;
    float2 n2 = normalize(float2(
        cardDistance(px + float2(e, 0.0), best) - cardDistance(px - float2(e, 0.0), best),
        cardDistance(px + float2(0.0, e), best) - cardDistance(px - float2(0.0, e), best)
    ) + float2(0.00001, 0.00001));
    float bevel = min(min(b.x, b.y) * 0.48, 19.0 * scale);
    float edge = clamp(1.0 + d / bevel, 0.0, 1.0);
    float slope = pow(edge, 1.65) * 0.94;
    float2 faceNormal = clamp(p / max(b, float2(1.0, 1.0)), float2(-1.0, -1.0), float2(1.0, 1.0)) * 0.045 * (1.0 - edge);
    float2 normalXY = n2 * slope + faceNormal;
    float3 normal = float3(normalXY, sqrt(max(1.0 - dot(normalXY, normalXY), 0.001)));

    // Snell: air (1.0) into glass (1.45); the rim bends more than the face.
    float3 ray = refract(float3(0.0, 0.0, -1.0), normal, 1.0 / 1.45);
    float thin = clamp(b.y * 2.0 / (220.0 * scale), 0.12, 1.0);
    float thickness = (18.0 + uConfig.y * 57.0) * scale * thin * (1.0 + pressure * 0.13 + energy * 0.12);
    float2 offset = ray.xy / max(-ray.z, 0.05) * thickness * uConfig.y;
    offset -= p * 0.016 * uConfig.y;
    float2 at = px + offset;

    float blur = uConfig.z * 10.0 * scale * thin;
    float3 c = blurred(at, blur);
    float2 split = n2 * pow(edge, 2.8) * uConfig.w * 2.6 * scale;
    c.r += (sampleScene(at + split).r - sampleScene(at).r) * 0.8;
    c.b += (sampleScene(at - split).b - sampleScene(at).b) * 0.8;

    float luma = dot(c, float3(0.2126, 0.7152, 0.0722));
    c = lerp(float3(luma, luma, luma), c, 1.035);
    float3 tint = lerp(float3(0.97, 0.985, 1.0), float3(0.16, 0.24, 0.34), uView.z);
    c = lerp(c, tint, uView.y + uConfig.z * 0.12 + uView.z * 0.10);

    float2 light = normalize(uPointer.xy - center + float2(-80.0, 150.0) * scale);
    float directional = pow(max(dot(n2, light), 0.0), 7.0);
    float opposite = pow(max(dot(n2, -light), 0.0), 7.0) * 0.52;
    float fresnel = 0.04 + 0.96 * pow(1.0 - normal.z, 5.0);
    float outline = 1.0 - smoothstep(0.12 * scale, 1.1 * scale, abs(d + 0.65 * scale));
    float edgeLight = (directional + opposite) * pow(edge, 4.0);
    float spec = edgeLight * 0.065 + outline * (0.018 + directional * 0.35 + opposite * 0.15);
    spec += fresnel * 0.035;
    float3 environment = sampleScene(px + n2 * 34.0 * scale);
    c = lerp(c, environment, fresnel * 0.12);
    c += lerp(float3(1.0, 1.0, 1.0), environment, 0.18) * spec;

    float caustic = exp(-pow((d + 3.0 * scale) / (1.65 * scale), 2.0));
    c += caustic * opposite * 0.038;
    float glint = exp(-length((px - uPointer.xy) / (float2(180.0, 150.0) * scale)) * 2.0);
    c += glint * 0.024 * (0.4 + hover);
    float2 face = p / max(b, float2(1.0, 1.0));
    float broadReflection = exp(-pow((face.x * 0.55 + face.y * 0.8 - light.x * 0.4) * 1.6, 2.0));
    float3 ambient = sampleScene(center + float2(-b.x * 0.6, b.y * 0.55));
    c = lerp(c, saturate(ambient + 0.15), broadReflection * (0.045 + pressure * 0.035));
    c -= pow(edge, 8.0) * max(dot(n2, float2(0.45, -0.89)), 0.0) * 0.085;

    float aa = max(fwidth(d) * 0.7, 0.5 * scale);
    float mask = 1.0 - smoothstep(-aa, aa, d);
    return float4(lerp(base, c, mask * strength), 1.0);
}
