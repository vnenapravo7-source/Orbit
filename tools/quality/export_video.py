"""Produce ONNX graphs for the optional video models. No Python on a user's PC.

Use PyTorch 2.8 CPU, onnx 1.19 and onnxruntime 1.23.2. Run in a folder with:
- model_clipped_noise.pth from m-tassano/fastdvdnet, MIT
- real.pth from the OpenMMLab RealBasicVSR c64b20 150k REDS release,
  Apache 2.0. Only generator_ema tensors are used.
The graph is assembled from the tensor names and validated against PyTorch.
No training scripts or third-party Python modules are imported.
"""

from hashlib import sha256
from pathlib import Path
import numpy as np
import onnx
import onnxruntime as rt
import torch
import torch.nn.functional as F


def checkpoint(filename, digest):
    path = Path(filename)
    if sha256(path.read_bytes()).hexdigest() != digest:
        raise ValueError(f"Incorrect weight file {filename}")
    return torch.load(path, weights_only=True, map_location="cpu")


class Restorer(torch.nn.Module):
    def __init__(self, tensors, prefix):
        super().__init__()
        self.keys = {}
        for key, value in tensors.items():
            if key.startswith(prefix):
                name = "b" + str(len(self.keys))
                self.register_buffer(name, value)
                self.keys[key[len(prefix):]] = name

    def weight(self, name):
        return getattr(self, self.keys[name])

    def conv(self, x, key, pad=1, stride=1, groups=1):
        bias_name = key + ".bias"
        bias = self.weight(bias_name) if bias_name in self.keys else None
        return F.conv2d(x, self.weight(key + ".weight"), bias, stride,
                        padding=pad, groups=groups)


class FiveFrames(Restorer):
    """Five chronological RGB planes triplets + one noise level map."""
    def block(self, x, key, groups=1, stride=1):
        def stage(z, index, stride, groups):
            y = self.conv(z, key + str(index), stride=stride, groups=groups)
            bn = key + str(index + 1) + "."
            w = lambda k: self.weight(bn + k)
            return F.relu(F.batch_norm(y, w("running_mean"), w("running_var"),
                                       w("weight"), w("bias"), training=False))
        first = stage(x, 0, stride, groups)
        if stride == 2:
            return self.block(first, key + "3.convblock.")
        if key.endswith("outc.convblock."):
            return self.conv(first, key + "3")
        return stage(first, 3, 1, 1)

    def decode(self, x, prefix):
        h = self.block(x, prefix + "0.convblock.")
        return F.pixel_shuffle(self.conv(h, prefix + "1"), 2)

    def denoise(self, frames, sigma, prefix):
        combined = torch.cat([v for frame in frames for v in (frame, sigma)], 1)
        level0 = self.block(combined, prefix + "inc.convblock.", groups=3)
        level1 = self.block(level0, prefix + "downc0.convblock.", stride=2)
        level2 = self.block(level1, prefix + "downc1.convblock.", stride=2)
        mid = self.decode(level2, prefix + "upc2.convblock.") + level1
        detail = self.decode(mid, prefix + "upc1.convblock.") + level0
        return frames[1] - self.block(detail, prefix + "outc.convblock.")

    def forward(self, x):
        sources = x[:, :15].split(3, dim=1)
        sigma = x[:, 15:16]
        stage = [self.denoise(sources[i:i+3], sigma, "temp1.") for i in range(3)]
        return self.denoise(stage, sigma, "temp2.")


class ThreeFrames(Restorer):
    """RealBasicVSR x4, sliding window of three, return the centre frame.

    Each tile has dimensions divisible by 32, so no resampling is needed
    before SPyNet. Compute only the propagation steps used by the middle
    reconstruction. The official default cleaning threshold is 255/255.
    """
    def stack(self, x, name):
        key = name + ".main."
        x = F.leaky_relu(self.conv(x, key+"0"), .1)
        for i in range(20):
            prefix = f"{key}2.{i}."
            residual = F.relu(self.conv(x, prefix+"conv1"))
            x = x + self.conv(residual, prefix+"conv2")
        return x

    @staticmethod
    def warp(value, vector, boundary):
        _, _, h, w = value.shape
        ys = torch.arange(h, dtype=value.dtype)
        xs = torch.arange(w, dtype=value.dtype)
        yy, xx = torch.meshgrid(ys, xs, indexing="ij")
        coords = torch.stack((xx, yy)).unsqueeze(0) + vector
        grid = torch.stack([2 * coords[:, 0] / (w-1) - 1,
                            2 * coords[:, 1] / (h-1) - 1], -1)
        return F.grid_sample(value, grid, padding_mode=boundary, align_corners=True)

    def flows(self, images):
        key = "basicvsr.spynet."
        normalized = (images - self.weight(key+"mean")) / self.weight(key+"std")
        paired = torch.cat((normalized[1:2].expand(2, -1, -1, -1),
                            torch.cat((normalized[2:3], normalized[:1]))), dim=1)
        pyramid = [paired]
        for _ in range(5):
            pyramid.append(F.avg_pool2d(pyramid[-1], 2))
        flow = torch.zeros_like(pyramid[-1][:, :2])
        for i, level in enumerate(reversed(pyramid)):
            if i:
                flow = F.interpolate(flow, scale_factor=2, mode="bilinear",
                                     align_corners=True) * 2
            warped = self.warp(level[:, 3:6], flow, "border")
            x = torch.cat((level[:, :3], warped, flow), 1)
            for j in range(5):
                x = self.conv(x, f"{key}basic_module.{i}.basic_module.{j}.conv", pad=3)
                if j < 4:
                    x = F.relu(x)
            flow = x + flow
        return flow

    def forward(self, x):
        frames = x.reshape(3, 3, x.size(2), x.size(3))
        clean = frames + self.conv(self.stack(frames, "image_cleaning.0"), "image_cleaning.1")
        flows = self.flows(clean)
        center = clean[1:2]
        state = center.new_zeros((1, 64, x.size(2), x.size(3)))
        aligned = []
        for i, direction in enumerate(("backward", "forward")):
            key = "basicvsr." + direction + "_resblocks"
            other = clean[2:3] if i == 0 else clean[:1]
            prior = self.stack(torch.cat((other, state), 1), key)
            aligned.append(self.stack(torch.cat((center, self.warp(
                prior, flows[i:i+1], "zeros")), 1), key))
        y = F.leaky_relu(self.conv(torch.cat(aligned, 1), "basicvsr.fusion", pad=0), .1)
        for i in (1, 2):
            y = F.leaky_relu(F.pixel_shuffle(self.conv(y, f"basicvsr.upsample{i}.upsample_conv"), 2), .1)
        y = F.leaky_relu(self.conv(y, "basicvsr.conv_hr"), .1)
        baseline = F.interpolate(center, scale_factor=4, mode="bilinear", align_corners=False)
        return baseline + self.conv(y, "basicvsr.conv_last")


def export(net, samples, path):
    net.eval()
    with torch.inference_mode():
        expected = net(samples).numpy()
        torch.onnx.export(net, samples, path, input_names=["frames"],
                          output_names=["result"], dynamo=False, opset_version=17)
    onnx.checker.check_model(path)
    options = rt.SessionOptions()
    options.intra_op_num_threads = 3
    engine = rt.InferenceSession(path, options, providers=["CPUExecutionProvider"])
    out = engine.run(None, {"frames": samples.numpy()})[0]
    diff = np.abs(out-expected)
    print(path, out.shape, diff.mean(), diff.max(), Path(path).stat().st_size,
          sha256(Path(path).read_bytes()).hexdigest(), flush=True)
    if not np.isfinite(out).all() or diff.mean() > 2e-5 or diff.max() > .005:
        raise ValueError("ONNX result differs from PyTorch")


if __name__ == "__main__":
    torch.set_num_threads(3)
    torch.manual_seed(4)
    denoise = checkpoint("model_clipped_noise.pth",
                         "8118974ac7defaa5037f73caf87e0cb53efcfa49ae77d55c05ab187f59e55949")
    x = torch.rand(1, 16, 192, 192)
    x[:, 15] = .06
    export(FiveFrames(denoise, "module."), x, "fastdvdnet-5-192.onnx")
    temporal = checkpoint("real.pth",
                          "52f77c2c835aaa3fe675b3959b2f85010a6c6f63f77f7e279394646e55a4e376")
    export(ThreeFrames(temporal["state_dict"], "generator_ema."),
           torch.rand(1, 9, 128, 128), "realbasicvsr-3-128.onnx")
