"""Optional cross-check of Check.ExternalVectors with the gguf 0.19.0 Python package."""
import gguf
import numpy as np

for kind, n in (("Q4_0", 18), ("Q8_0", 34), ("Q4_K", 144)):
    payload = np.array([(i * 37 + 11) % 256 for i in range(n)], dtype=np.uint8)
    payload[:2] = [0, 48]  # 0.125
    if kind == "Q4_K":
        payload[2:4] = [0, 52]  # 0.25
    values = gguf.dequantize(payload[None, :], gguf.GGMLQuantizationType[kind]).ravel()
    x = (np.arange(len(values)) % 17 - 8).astype(np.float64)
    print(kind, "sum", values.sum(dtype=np.float64), "dot", values @ x, "norm2", values @ values)
