"""Offline photo recognizer probe. See docs/gestures.md for the source data."""
import argparse
import collections
import hashlib
from pathlib import Path
import struct
import subprocess
import zipfile

import numpy as np


def pinned(path, expected):
    if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
        raise ValueError(f"Unexpected reference file: {path}")
    return path


def send(app, data):
    app.stdin.write(data)
    app.stdin.flush()


def asset(app, command, data):
    send(app, struct.pack("<BI", command, len(data)) + data)


# Ordered by file name after taking the first N archive entries per category.
HAGRID = {
    "call": "e1b5375cf90651adf81ab30025d3db1062e215fb9c3cdc2d9cdb0d1a23a38bd5",
    "fist": "3f0677f7a65405fd2301f6072c9d882a5151427056dd0aefc307f72936d6ba26",
    "one": "f3833f2b5a5257fc1fedd3e286fc7e9e8d9f700091c4f1915eb546931a3a60b8",
    "palm": "192422930547b01a121f4f3aa0e15463c51e5fecd7d403a1aceafde0e8c2eb7e",
    "peace": "d1562bf652c24868eb561709f121eb095c07336b4317eb2a4a6b29ef69c2363b",
    "rock": "7e4271734bfbbe8b2d3731c62f7f8f99fe76a4008b35861c57146abc4e19fd35",
    "stop": "a7fd75a5be5ee0698783abb086467e1d5f5e64da23c2a82fdbac44b1af833de5",
    "three": "9df9c46a466b60ca51730a431c949d3be38522b942441a67759d2e78acaa91d9",
    "three2": "b72ef701551eb581e902ae34c26f6784f4cd0321d61dc1a218ef3aab22b64f07",
    "two_up": "8cdf436e549e922aefee7877ac95d6e9f023865612fbd2c8e244eaf9e7d42986",
}


def hagrid(path):
    for group, digest in HAGRID.items():
        limit = 160 if group in {"rock", "one"} else 60
        if path.is_dir():
            files = sorted((path / group).glob("*.jpg"))
            data = [item.read_bytes() for item in files]
        else:
            with zipfile.ZipFile(path) as archive:
                files = [i for i in archive.infolist() if f"/train_val_{group}/" in i.filename
                         and i.filename.endswith(".jpg") and i.file_size <= 2097152][:limit]
                data = [archive.read(i) for i in sorted(files, key=lambda x: x.filename)]
        if len(data) != limit or hashlib.sha256(b"".join(data)).hexdigest() != digest:
            raise ValueError(f"Unexpected reference data: {group}")
        yield group, data


def images(app, args):
    import onnxruntime as ort

    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 2

    def model(filename, sha):
        path = pinned(args.models / filename, sha)
        return ort.InferenceSession(str(path), opts, providers=["CPUExecutionProvider"])

    palm = model("palm_detection_mediapipe_2023feb.onnx",
                 "78ff51c38496b7fc8b8ebdb6cc8c1abb02fa6c38427c6848254cdaba57fcce7c")
    hand = model("handpose_estimation_mediapipe_2023feb.onnx",
                 "db0898ae717b76b075d9bf563af315b29562e11f8df5027a1ef07b02bef6d81c")
    face = model("portrait-yunet-2023mar.onnx",
                 "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4")
    names = [f"{name}_{step}" for name in ("cls", "obj", "bbox", "kps") for step in (8, 16, 32)]

    def inference(session, side):
        data = np.frombuffer(app.stdout.read(side * side * 12), dtype="<f4")
        result = session.run(None, {"input_1": data.reshape(1, side, side, 3)})
        send(app, result[0].tobytes() + result[1].tobytes())

    def classify(data):
        asset(app, 2, data)
        inference(palm, 192)
        if app.stdout.read(1) != b"\x01":
            return False, False, 0, 0
        inference(hand, 224)
        index = app.stdout.read(1) == b"\x01"
        if index:
            raw = np.frombuffer(app.stdout.read(640 * 640 * 12), dtype="<f4")
            out = face.run(names, {"input": raw.reshape(1, 3, 640, 640)})
            send(app, b"".join(v.tobytes() for v in out))
        shape, accepted = app.stdout.read(2)
        return True, index, shape, accepted

    def summarize(label, results):
        hand_seen, index, shapes, raised = zip(*results)
        print(f"{label} n={len(results)} hand={sum(hand_seen)} index={sum(index)} "
              f"shapes={dict(collections.Counter(shapes))} raised={dict(collections.Counter(raised))}",
              flush=True)

    print("0 none, 1 palm, 2 V, 3 fist, 6 shush, 7 horns")
    if args.shush:
        files = sorted(args.shush.glob("*.jpg"))
        if not files:
            raise ValueError("The test directory has no JPEG photos")
        summarize("Shush", [classify(p.read_bytes()) for p in files])
    if args.hagrid:
        for name, group in hagrid(args.hagrid):
            results = [classify(data) for data in group]
            summarize("HaGRID " + name, results)
            summarize("  held out", results[len(results) * 3 // 5:])
    if args.rps:
        dataset = pinned(args.rps, "869156b6e40854d508b016c0da22b7899f08d3cefb115c4de0d12a07b7a3afd6")
        with zipfile.ZipFile(dataset) as archive:
            for name in ("none", "paper", "scissors", "rock"):
                results = [classify(archive.read(item)) for item in archive.namelist()
                           if item.endswith(".jpg") and item.split("/")[1] == name]
                if len(results) != 125:
                    raise ValueError("Incomplete RPS data")
                summarize("RPS " + name, results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=Path("target/GestureTests.exe"))
    parser.add_argument("--mono", type=Path)
    parser.add_argument("--rps", type=Path)
    parser.add_argument("--models", type=Path, required=True)
    parser.add_argument("--hagrid", type=Path)
    parser.add_argument("--shush", type=Path)
    args = parser.parse_args()
    if not (args.shush or args.rps or args.hagrid):
        parser.error("Pass --shush, --hagrid or --rps")
    command = [str(args.exe.resolve()), "--samples"]
    if args.mono:
        command.insert(0, str(args.mono))
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as app:
        try:
            images(app, args)
            send(app, b"\0")
        except Exception:
            app.kill()
            raise
        if app.wait(timeout=10) != 0:
            raise RuntimeError("GestureTests failed")


if __name__ == "__main__":
    main()
