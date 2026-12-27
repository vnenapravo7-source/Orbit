"""Reproduce the optional compact luminance models used by sTools Camera.

Runs offline after installation of the pinned tools. Only CC0/public-domain
samples shipped in the scikit-image wheel are used, never webcam/user data.
There is no Python runtime in the shipped app. ONNX uses only Conv and Relu.
"""
import argparse
import hashlib
import io
import random
import time
from pathlib import Path
import numpy as np
import onnx
from onnx import helper, TensorProto, numpy_helper
import onnxruntime as rt
from PIL import Image
import torch
from torch import nn
from torch.nn import functional as F
import importlib.util

TRAIN = ('camera.png', 'brick.png', 'grass.png', 'chelsea.png', 'gravel.png',
         'coffee.png', 'text.png', 'cell.png', 'rocket.jpg', 'horse.png')
TEST = ('astronaut.png', 'hubble_deep_field.jpg')
MODES = {'x2': 4, 'x15': 3, 'noise': 2, 'detail': 2, 'deblock': 2, 'motion': 2, 'night': 2}
DATA = Path(importlib.util.find_spec("skimage").origin).parent / 'data'


def images(names):
    samples = []
    for name in names:
        with Image.open(DATA / name) as im:
            samples.append(torch.tensor(np.array(im.convert('L')), dtype=torch.float32) / 255)
    return samples


def sizes(image, width):
    return F.interpolate(image, (width, width), mode="bicubic", align_corners=False, antialias=True).clamp(0, 1)


def jpeg(x, quality):
    s = x.shape
    im = Image.fromarray((x.view(-1, s[-1]).numpy() * 255).round().astype('uint8'))
    f = io.BytesIO()
    im.save(f, format='JPEG', quality=quality)
    f.seek(0)
    return torch.tensor(np.array(Image.open(f)), dtype=torch.float32).view(*s) / 255


def sample(mode, pool, count, block, train):
    k = MODES[mode]
    side = block * k
    orig = side * random.choice([1, 1, 1, 2]) if train else side
    batch = []
    for _ in range(count):
        scene = random.choice(pool)
        h, w = scene.shape
        y, x = random.randint(0, h - orig), random.randint(0, w - orig)
        batch.append(scene[y:y+orig, x:x+orig])
    hr = torch.stack(batch).unsqueeze(1)
    if orig != side:
        hr = sizes(hr, side)
    if train:
        hr = torch.rot90(hr, random.randrange(4), (-2, -1)).contiguous()
        if random.randrange(2):
            hr = hr.flip(-1)
        if random.randrange(3) == 1:
            hr = 1 - hr
        hr = ((hr - .5) * (.5 + torch.rand(count, 1, 1, 1)) + .35 + torch.rand(count, 1, 1, 1)*.3).clamp(0, 1)
    if k > 2:
        low = sizes(hr, block * 2)
        if train and random.random() < .28:
            low = jpeg(low, random.randint(70, 96))
    elif mode == 'noise':
        # Mixed read and shot noise. Retain a fraction of clean training frames.
        noise = torch.rand(count, 1, 1, 1) * .10 if train else .045
        low = hr + torch.randn_like(hr) * noise * (.6 + .8 * hr)
    elif mode == 'detail':
        low = F.avg_pool2d(F.pad(hr, (1, 1, 1, 1), mode='reflect'), 3, stride=1)
        low = low.lerp(hr, random.uniform(.1, .7) if train else .28)
    elif mode == 'deblock':
        low = jpeg(hr, random.randint(16, 85) if train else 29)
    elif mode == 'motion':
        length = random.choice((3, 5, 7)) if train else 5
        kernel = torch.zeros(1, 1, length, length)
        direction = random.randrange(4) if train else 0
        if direction == 0:
            kernel[0, 0, length//2, :] = 1
        elif direction == 1:
            kernel[0, 0, :, length//2] = 1
        else:
            kernel[0, 0] = torch.eye(length)
            if direction == 3:
                kernel = kernel.flip(-1)
        low = F.conv2d(F.pad(hr, (length//2,)*4, mode='reflect'), kernel/length)
        low = low.lerp(hr, random.uniform(0, .35) if train else .1)
    else:
        gamma = 1.65 + torch.rand(count, 1, 1, 1) * .8 if train else 2.0
        low = hr.pow(gamma) * (random.uniform(.63, .93) if train else .76)
        low = low + torch.randn_like(low) * .007
    if mode not in ('noise', 'night') and train:
        low = low + torch.randn_like(low) * random.uniform(0, .006)
    low = low.clamp(0, 1)
    base = low if k == 2 else F.interpolate(low, size=(side, side), mode='bilinear', align_corners=False)
    return F.pixel_unshuffle(low * 2 - 1, 2).contiguous(), base, hr


# On the wire only residuals are predicted. The caller retains full resolution
# and colour, limits enhancement, and can disable any individual stage.
def network(k):
    return nn.Sequential(nn.Conv2d(4, 20, 3, padding=1), nn.ReLU(),
                         nn.Conv2d(20, 16, 1), nn.ReLU(),
                         nn.Conv2d(16, 16, 3, padding=1), nn.ReLU(),
                         nn.Conv2d(16, 16, 3, padding=1), nn.ReLU(),
                         nn.Conv2d(16, k*k, 3, padding=1))


def export(net, k, file):
    weights = []
    nodes = []
    prev = 'input'
    for i, layer in enumerate(net):
        out = 'residual' if i == len(net)-1 else 'x'+str(i)
        if isinstance(layer, nn.Conv2d):
            w, b = 'w'+str(i), 'b'+str(i)
            weights.extend([numpy_helper.from_array(layer.weight.detach().numpy(), w),
                            numpy_helper.from_array(layer.bias.detach().numpy(), b)])
            nodes.append(helper.make_node('Conv', [prev, w, b], [out],
                                          kernel_shape=list(layer.kernel_size), pads=list(layer.padding)*2))
        else:
            nodes.append(helper.make_node('Relu', [prev], [out]))
        prev = out
    def info(name, channels):
        return helper.make_tensor_value_info(name, TensorProto.FLOAT, [1, channels, 'height', 'width'])
    graph = helper.make_graph(nodes, 'sTools Camera', [info('input', 4)], [info('residual', k*k)], weights)
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid('', 11)], producer_name='sTools', ir_version=7)
    onnx.checker.check_model(model)
    onnx.save(model, file)


def run(mode, out, steps):
    seed = 12091 + list(MODES).index(mode)
    torch.manual_seed(seed)
    random.seed(seed)
    torch.set_num_threads(2)
    k = MODES[mode]
    train = images(TRAIN)
    test = images(TEST)
    net = network(k)
    opt = torch.optim.AdamW(net.parameters(), lr=.0025, weight_decay=.00001)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, steps, eta_min=.00012)
    start = time.monotonic()
    for i in range(steps):
        x, base, hr = sample(mode, train, 20, 14, True)
        pred = base + F.pixel_shuffle(net(x), k) / 4
        # Ignore the artificial padding at the border of each training crop.
        error = pred[..., k:-k, k:-k] - hr[..., k:-k, k:-k]
        loss = torch.sqrt(error.square()+1e-6).mean() + .6*error.square().mean()
        opt.zero_grad(set_to_none=True)
        loss.backward()
        opt.step()
        sched.step()
        if i % 500 == 0:
            print(mode, i, round(loss.item(), 5), round(time.monotonic()-start, 1), flush=True)
    file = out / ('stools-camera-'+mode+'-v1.onnx')
    export(net, k, file)
    # Test the exported model with the same input/output layout as the app.
    settings = rt.SessionOptions()
    settings.intra_op_num_threads = 2
    session = rt.InferenceSession(str(file), sess_options=settings, providers=['CPUExecutionProvider'])
    random.seed(190)
    torch.manual_seed(190)
    x, base, hr = sample(mode, test, 40, 48, False)
    residual = torch.from_numpy(np.concatenate([session.run(None, {'input': a[None].numpy()})[0] for a in x]))
    assert (residual-net(x)).abs().max().item() < .00015
    output = (base + F.pixel_shuffle(residual, k)/4).clamp(0, 1)
    def score(y):
        return -10 * torch.log10(((y - hr)[..., k:-k, k:-k]**2).mean()).item()
    pre, post = score(base), score(output)
    print(file.name, file.stat().st_size, hashlib.sha256(file.read_bytes()).hexdigest(),
          'held-out PSNR, baseline and reconstruction', round(pre, 3), round(post, 3),
          'duration', round(time.monotonic()-start, 1), flush=True)
    if post <= pre:
        print(mode, 'failed quality check', flush=True)
        file.rename(file.with_suffix('.rejected'))


if __name__ == '__main__':
    args = argparse.ArgumentParser()
    args.add_argument('out', type=Path)
    args.add_argument('--modes', nargs='+', choices=MODES, default=list(MODES))
    args.add_argument('--steps', type=int, default=2600)
    spec = args.parse_args()
    spec.out.mkdir(parents=True, exist_ok=True)
    for name in spec.modes:
        run(name, spec.out, spec.steps)
