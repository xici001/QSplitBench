// Compiled once per shape and group width. One workgroup owns one output row.
// Weight bytes are never expanded into a floating-point matrix in device memory.
StructuredBuffer<uint> weights : register(t0);
StructuredBuffer<float4> inputVec : register(t1);
RWStructuredBuffer<float> result : register(u0);
groupshared float partial[LANES];

uint wordAt(uint offset) {
    uint w = weights[offset >> 2];
    if ((offset & 2) == 0) return w;
    return (w >> 16) | (weights[(offset >> 2) + 1] << 16);
}

float halfAt(uint offset) {
    return f16tof32(weights[offset >> 2] >> ((offset & 2) * 8));
}

uint4 unpack4(uint w) {
    return (w.xxxx >> uint4(0,8,16,24)) & 255;
}

// Decode the two adjacent groups together. Each lane holds two coefficients
// separated by 8 bits, preserving the top two bits from each scale byte.
uint2 coefficients(uint base, uint pair) {
    uint at = (base >> 2) + 1;
    uint shift = (pair & 1) * 16;
    uint2 ab = uint2(weights[at], weights[at + 1]) >> shift;
    if (pair < 2) return ab & 0x3f3f;
    uint tail = weights[at + 2] >> shift;
    return ((ab & 0xc0c0) >> 2) | (uint2(tail, tail >> 4) & 0x0f0f);
}

[numthreads(LANES, 1, 1)]
void Gemv(uint3 group : SV_GroupID, uint tid : SV_GroupIndex) {
    uint row = group.x * ROW_BYTES;
    float sum = 0;
#if FORMAT == 12
    [loop] for (uint i = tid; i < COLS / 8; i += LANES) {
        uint base = row + (i >> 5) * 144;
        uint pair = (i >> 3) & 3;
        uint4 q = unpack4(weights[((base + 16) >> 2) + (i & 31)]);
        uint2 packed = coefficients(base, pair);
        uint2 a = packed & 255;
        uint2 b = packed >> 8;
        float d = halfAt(base), m = halfAt(base + 2);
        uint x = (i >> 3) * 16 + (i & 7);
        sum += dot(float4(q & 15) * (d * a.x) - m * a.y, inputVec[x]);
        sum += dot(float4(q >> 4) * (d * b.x) - m * b.y, inputVec[x + 8]);
    }
#elif FORMAT == 2
    [loop] for (uint i = tid; i < COLS / 8; i += LANES) {
        uint base = row + (i >> 2) * 18;
        float d = halfAt(base);
        uint4 q = unpack4(wordAt(base + 2 + (i & 3) * 4));
        uint x = (i >> 2) * 8 + (i & 3);
        sum += dot((float4(q & 15) - 8.0) * d, inputVec[x]);
        sum += dot((float4(q >> 4) - 8.0) * d, inputVec[x + 4]);
    }
#elif FORMAT == 8
    [loop] for (uint i = tid; i < COLS / 4; i += LANES) {
        uint base = row + (i >> 3) * 34;
        int4 q = int4(unpack4(wordAt(base + 2 + (i & 7) * 4)) << 24) >> 24;
        sum += dot(float4(q) * halfAt(base), inputVec[i]);
    }
#endif
    partial[tid] = sum;
    GroupMemoryBarrierWithGroupSync();
    [unroll] for (uint stride = LANES / 2; stride > 0; stride >>= 1) {
        if (tid < stride) partial[tid] += partial[tid + stride];
        GroupMemoryBarrierWithGroupSync();
    }
    if (tid == 0) result[group.x] = partial[0];
}
