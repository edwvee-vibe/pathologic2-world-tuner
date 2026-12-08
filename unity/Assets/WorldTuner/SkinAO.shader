// Ambient occlusion for forward-rendered skin (Pathologic 2 World Tuner).
// The game's SSAO (Amplify Occlusion, Deferred mode) only darkens the G-buffer, and NPC skin
// (Pre-Integrated Skin) is forward-only, so faces and hands get no occlusion at all.
// Pass 0 draws visible skin renderers into a mask: camera-space smooth normal (rgb) and eye depth (a).
// Pass 1 computes occlusion (scalable AO, as in Post Processing Stack v2) for mask pixels only.
// Passes 2 and 3 blur it inside the mask (depth- and normal-aware), pass 4 multiplies the camera image.
Shader "Hidden/WorldTuner/SkinAO"
{
    Properties
    {
        _MainTex ("", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    float4 _MainTex_TexelSize;
    sampler2D _SkinAO_Mask;          // rgb: camera-space normal, a: eye depth (0 = no skin)
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

    float4x4 _SkinAO_WorldToCamera;  // camera transform without scale, +z forward
    float4 _SkinAO_Proj;             // x: P11, y: P22, z: P13, w: P23 (camera projection)
    float4 _SkinAO_Params;           // x: radius (m), y: sample count, z: max distance (m), w: fade length (m)
    float4 _SkinAO_Params2;          // x: intensity, y: blur step (px)

    float3 ReconstructViewPos(float2 uv, float depth)
    {
        float2 p = (uv * 2.0 - 1.0 - _SkinAO_Proj.zw) / _SkinAO_Proj.xy;
        return float3(p * depth, depth);
    }

    // Eye depth of the nearest surface: the scene depth texture may or may not contain forward objects,
    // so the skin mask depth is merged in.
    float SampleDepth(float2 uv)
    {
        float scene = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(uv, 0, 0)));
        float skin = tex2Dlod(_SkinAO_Mask, float4(uv, 0, 0)).a;
        return skin > 0 ? min(scene, skin) : scene;
    }

    float UVRandom(float u, float v)
    {
        float f = dot(float2(12.9898, 78.233), float2(u, v));
        return frac(43758.5453 * sin(f));
    }

    float GradientNoise(float2 pixel)
    {
        return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
    }

    float3 PickSamplePoint(float2 pixel, float index, float count)
    {
        float gn = GradientNoise(pixel);
        float u = frac(UVRandom(0.0, index) + gn) * 2.0 - 1.0;
        float theta = (UVRandom(1.0, index) + gn) * UNITY_TWO_PI;
        float3 v = float3(cos(theta) * sqrt(1.0 - u * u), sin(theta) * sqrt(1.0 - u * u), u);
        // Denser near the centre.
        float l = sqrt((index + 1.0) / count);
        return v * l;
    }

    // ---- Pass 0: skin mask ----
    struct MaskV2F
    {
        float4 pos : SV_POSITION;
        float3 normal : TEXCOORD0;
        float depth : TEXCOORD1;
    };

    MaskV2F VertMask(appdata_base v)
    {
        MaskV2F o;
        o.pos = UnityObjectToClipPos(v.vertex);
        float3 n = UnityObjectToWorldNormal(v.normal);
        o.normal = mul((float3x3)_SkinAO_WorldToCamera, n);
        o.depth = -UnityObjectToViewPos(v.vertex).z;
        return o;
    }

    float4 FragMask(MaskV2F i) : SV_Target
    {
        return float4(normalize(i.normal), i.depth);
    }

    // ---- Pass 1: occlusion ----
    float4 FragAO(v2f_img i) : SV_Target
    {
        float4 mask = tex2D(_SkinAO_Mask, i.uv);
        if (mask.a <= 0)
        {
            return 0;
        }
        float depth = mask.a;
        float fade = saturate((_SkinAO_Params.z - depth) / _SkinAO_Params.w);
        if (fade <= 0)
        {
            return 0;
        }
        float3 normal = normalize(mask.rgb);
        float3 pos = ReconstructViewPos(i.uv, depth);
        float radius = _SkinAO_Params.x;
        int count = (int)_SkinAO_Params.y;
        float2 pixel = i.uv * _MainTex_TexelSize.zw;

        const float kBeta = 0.002;
        const float kEpsilon = 1e-4;
        float sum = 0;
        for (int s = 0; s < count; s++)
        {
            float3 v1 = PickSamplePoint(pixel, s, count);
            v1 = faceforward(v1, -normal, v1);
            float3 p1 = pos + v1 * radius;
            float2 uv1 = (p1.xy * _SkinAO_Proj.xy / p1.z + _SkinAO_Proj.zw + 1.0) * 0.5;
            float d1 = SampleDepth(uv1);
            float3 p2 = ReconstructViewPos(uv1, d1);
            float3 v2 = p2 - pos;
            float a1 = max(dot(v2, normal) - kBeta * depth, 0.0);
            float a2 = dot(v2, v2) + kEpsilon;
            sum += a1 / a2;
        }
        float occlusion = pow(saturate(sum * radius / count), 0.6) * fade;
        return float4(occlusion, 0, 0, 1);
    }

    // ---- Passes 2, 3: blur inside the mask ----
    float4 Blur(float2 uv, float2 dir)
    {
        float4 mask = tex2D(_SkinAO_Mask, uv);
        if (mask.a <= 0)
        {
            return 0;
        }
        float3 n0 = normalize(mask.rgb);
        float d0 = mask.a;
        const float weights[5] = { 0.2270270, 0.1945946, 0.1216216, 0.0540540, 0.0162162 };
        float sum = tex2D(_MainTex, uv).r * weights[0];
        float total = weights[0];
        float2 stepUv = dir * _MainTex_TexelSize.xy * _SkinAO_Params2.y;
        for (int k = 1; k < 5; k++)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                float2 uv1 = uv + stepUv * (k * side);
                float4 m1 = tex2D(_SkinAO_Mask, uv1);
                if (m1.a > 0)
                {
                    float w = weights[k];
                    w *= saturate(1.0 - abs(m1.a - d0) / (0.02 * d0 + 0.01));
                    w *= saturate(dot(n0, normalize(m1.rgb)) * 2.0 - 1.0);
                    sum += tex2D(_MainTex, uv1).r * w;
                    total += w;
                }
            }
        }
        return float4(sum / total, 0, 0, 1);
    }

    float4 FragBlurH(v2f_img i) : SV_Target { return Blur(i.uv, float2(1, 0)); }
    float4 FragBlurV(v2f_img i) : SV_Target { return Blur(i.uv, float2(0, 1)); }

    // ---- Pass 4: composite (Blend DstColor Zero) ----
    float4 FragComposite(v2f_img i) : SV_Target
    {
        float occlusion = tex2D(_MainTex, i.uv).r;
        float k = 1.0 - saturate(occlusion * _SkinAO_Params2.x);
        return float4(k, k, k, 1);
    }

    // ---- Pass 5: debug, skin painted with its occlusion (Blend SrcAlpha OneMinusSrcAlpha) ----
    float4 FragDebug(v2f_img i) : SV_Target
    {
        float occlusion = tex2D(_MainTex, i.uv).r;
        float k = 1.0 - saturate(occlusion * _SkinAO_Params2.x);
        return float4(k, k, k, tex2D(_SkinAO_Mask, i.uv).a > 0 ? 1 : 0);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass // 0: mask
        {
            Cull Back
            ZTest LEqual
            Offset -1, -1
            CGPROGRAM
            #pragma vertex VertMask
            #pragma fragment FragMask
            #pragma target 3.5
            ENDCG
        }

        Pass // 1: occlusion
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragAO
            #pragma target 3.5
            ENDCG
        }

        Pass // 2: horizontal blur
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragBlurH
            #pragma target 3.5
            ENDCG
        }

        Pass // 3: vertical blur
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragBlurV
            #pragma target 3.5
            ENDCG
        }

        Pass // 4: composite
        {
            Blend DstColor Zero
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragComposite
            #pragma target 3.5
            ENDCG
        }

        Pass // 5: debug
        {
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragDebug
            #pragma target 3.5
            ENDCG
        }
    }
    Fallback Off
}
