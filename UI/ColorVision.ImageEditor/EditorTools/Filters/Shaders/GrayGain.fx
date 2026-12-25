// fxc /T ps_2_0 /E main /Fo GrayGain.ps GrayGain.fx
sampler2D Input : register(s0);
sampler2D Curve : register(s1);
float2 Center : register(c0);
float2 AxisX : register(c1);
float2 AxisY : register(c2);
float Ellipse : register(c3);

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 source = tex2D(Input, uv);
    float2 delta = uv - Center;
    float2 p = float2(dot(delta, AxisX), dot(delta, AxisY));
    float distance = lerp(max(abs(p.x), abs(p.y)), dot(p, p), Ellipse);
    float luminance = dot(source.rgb, float3(0.299, 0.587, 0.114)) / max(source.a, 0.0001);
    float3 encoded = tex2D(Curve, float2((saturate(luminance) * 255 + 0.5) / 256, 0.5)).rgb;
    float gain = dot(encoded, float3(1.0, 3.0, 16.0));
    float3 adjusted = min(source.rgb * gain, source.a);
    return float4(lerp(source.rgb, adjusted, step(distance, 1.0)), source.a);
}
