// Silt and bubbles. Lit and fogged here because the game's particle shader is not available to the mod.
Shader "Hidden/Regraphiced/Particles"
{
    SubShader
    {
        Tags { "Queue" = "Transparent-10" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        Pass
        {
            Blend One OneMinusSrcAlpha
            ZWrite Off Cull Off
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            #define MAX_LAMPS 8
            sampler2D_float _CameraDepthTexture;
            float4 _RgLampPos[MAX_LAMPS], _RgLampColor[MAX_LAMPS], _RgLampDir[MAX_LAMPS];
            int _RgLampCount;
            float4 _RgFogOut;     // extinction per metre
            float4 _RgAmbient;    // light from above, already dimmed by depth
            float _Bubble;

            struct appdata { float4 pos : POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; };
            struct v2f { float4 pos : SV_POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; float4 scr : TEXCOORD1; float3 light : TEXCOORD2; float3 fog : TEXCOORD3; };

            v2f vert(appdata v)
            {
                v2f o;
                float3 w = mul(unity_ObjectToWorld, v.pos).xyz;
                o.pos = UnityWorldToClipPos(w);
                o.color = v.color; o.uv = v.uv;
                o.scr = ComputeScreenPos(o.pos);
                o.scr.z = -mul(UNITY_MATRIX_V, float4(w, 1)).z;
                o.light = _RgAmbient.rgb;
                for (int l = 0; l < _RgLampCount; l++)
                {
                    float3 d = w - _RgLampPos[l].xyz;
                    float d2 = dot(d, d), x = d2 / (_RgLampPos[l].w * _RgLampPos[l].w);
                    float att = saturate(1 - x * x) / (1 + 25 * x);
                    if (_RgLampColor[l].w > -1.5)
                        att *= saturate((dot(d / sqrt(d2 + 1e-4), _RgLampDir[l].xyz) - _RgLampColor[l].w) * _RgLampDir[l].w);
                    o.light += _RgLampColor[l].rgb * att * 0.6;
                }
                o.fog = exp(-_RgFogOut.rgb * length(w - _WorldSpaceCameraPos));
                return o;
            }

            float Hash(float2 p) { return frac(sin(dot(p, float2(12.9898, 78.233))) * 43758.5453); }
            float Noise(float2 p)
            {
                float2 c = floor(p), f = p - c; f = f * f * (3 - 2 * f);
                return lerp(lerp(Hash(c), Hash(c + float2(1, 0)), f.x), lerp(Hash(c + float2(0, 1)), Hash(c + 1), f.x), f.y);
            }

            float4 frag(v2f i) : SV_Target
            {
                float2 q = i.uv * 2 - 1;
                float r = length(q);
                if (r > 1) discard;
                float scene = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.scr.xy / i.scr.w));
                float a; float3 c = i.color.rgb * i.light;
                if (_Bubble > 1.5)
                {
                    // Embers: tiny, white-hot in the middle, light only.
                    float hot = pow(1 - r, 2) * i.color.a;
                    return float4(lerp(float3(1, 0.22, 0.03), float3(1, 0.7, 0.35), hot * hot) * hot * 9, 0);
                }
                if (_Bubble > 0.5)
                {
                    // Thin shell, bright rim, a highlight up and to the left.
                    float rim = pow(r, 5) * smoothstep(1, 0.9, r);
                    float spark = smoothstep(0.28, 0.05, length(q - float2(-0.35, 0.4)));
                    a = (rim * 0.75 + spark + 0.06) * i.color.a * saturate((scene - i.scr.z) * 20);
                    c *= 1.3 + spark * 2;     // they mirror the bright surface above
                }
                else
                {
                    c *= 1.4;     // vertex colours stop at 1
                    float n = Noise(i.uv * 4 + i.color.a * 40) * 0.6 + Noise(i.uv * 9) * 0.4;
                    a = pow(1 - r, 1.3) * n * 1.4 * i.color.a * saturate((scene - i.scr.z) * 1.5) * saturate(i.scr.z - 0.4);
                }
                a = saturate(a) * i.fog.g;
                return float4(c * a * i.fog / max(i.fog.g, 1e-3), a);
            }
            ENDCG
        }
    }
}
