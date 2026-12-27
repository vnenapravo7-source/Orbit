"""Optional, offline recognizer probe. See docs/gestures.md for data sources."""
import argparse
import collections
import csv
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


def images(app, dataset, models):
    import onnxruntime as ort

    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 2

    def model(filename, sha):
        path = pinned(models / filename, sha)
        return ort.InferenceSession(str(path), opts, providers=["CPUExecutionProvider"])

    palm = model("palm_detection_mediapipe_2023feb.onnx",
                 "78ff51c38496b7fc8b8ebdb6cc8c1abb02fa6c38427c6848254cdaba57fcce7c")
    hand = model("handpose_estimation_mediapipe_2023feb.onnx",
                 "db0898ae717b76b075d9bf563af315b29562e11f8df5027a1ef07b02bef6d81c")
    dataset = pinned(dataset, "869156b6e40854d508b016c0da22b7899f08d3cefb115c4de0d12a07b7a3afd6")

    def inference(session, side):
        data = np.frombuffer(app.stdout.read(side * side * 12), dtype="<f4")
        result = session.run(None, {"input_1": data.reshape(1, side, side, 3)})
        send(app, result[0].tobytes() + result[1].tobytes())

    with zipfile.ZipFile(dataset) as archive:
        for index, name in enumerate(("none", "paper", "scissors", "rock")):
            detected = collections.Counter()
            raised = collections.Counter()
            for item in archive.namelist():
                if item.endswith(".jpg") and item.split("/")[1] == name:
                    asset(app, 1, archive.read(item))
                    inference(palm, 192)
                    if app.stdout.read(1) == b"\x01":
                        inference(hand, 224)
                        shape, accepted = app.stdout.read(2)
                    else:
                        shape, accepted = 0, 0
                    detected[shape] += 1
                    raised[accepted] += 1
            if sum(detected.values()) != 125:
                raise ValueError("Incomplete RPS data")
            print(f"{name}: shape {detected[index]}/125, raised {raised[index]}/125")


def audio(app, root):
    def decode(name):
        return subprocess.check_output([
            "ffmpeg", "-v", "error", "-nostdin", "-i", str(root / "audio" / name),
            "-ar", "16000", "-ac", "1", "-f", "s16le", "-",
        ])

    def hits(data):
        asset(app, 2, data)
        return np.frombuffer(app.stdout.read(16), dtype="uint8").reshape(4, 4)

    positives = []
    negatives = []
    # Consecutive pairs of naturally spaced claps. No changes inside a pair.
    starts = {
        "2-76408-A-22.wav": [(19, 70), (61, 111), (104, 153), (143, 197), (183, 241),
                             (226, 279), (265, 321), (309, 360), (349, 399), (389, 442), (427, 478)],
        "3-197435-A-22.wav": [(46, 117), (110, 183), (173, 245), (236, 310), (300, 377), (362, 446)],
        "3-197435-B-22.wav": [(26, 101), (89, 168), (158, 242), (223, 302), (293, 369), (359, 434)],
    }
    for name, pairs in starts.items():
        data = decode(name)
        for start, end in pairs:
            positives.append(hits(data[(start - 17) * 320:(end + 18) * 320]) == 1)
    with (root / "meta" / "esc50.csv").open(newline="", encoding="utf-8") as file:
        for row in csv.DictReader(file):
            if row["category"] in {"door_wood_knock", "mouse_click", "keyboard_typing"}:
                if Path(row["filename"]).name != row["filename"] or not row["filename"].endswith(".wav"):
                    raise ValueError("Unexpected ESC-50 file")
                negatives.append(hits(decode(row["filename"])) > 0)
    if len(negatives) != 120:
        raise ValueError("Incomplete ESC-50 data")
    print("Gains 100%, 25%, 50%, 175% (rows). PCM phases 0, 40, 80, 120 samples (columns).")
    print("Pairs recognized once / 23\n", np.sum(positives, axis=0))
    print("Other sounds with a false command / 120\n", np.sum(negatives, axis=0))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=Path("target/GestureTests.exe"))
    parser.add_argument("--mono", type=Path)
    parser.add_argument("--rps", type=Path)
    parser.add_argument("--models", type=Path)
    parser.add_argument("--esc", type=Path)
    args = parser.parse_args()
    if not (args.esc or args.rps) or (args.rps and not args.models):
        parser.error("Pass --esc and/or the pair --rps, --models")
    command = [str(args.exe.resolve()), "--samples"]
    if args.mono:
        command.insert(0, str(args.mono))
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as app:
        try:
            if args.rps:
                images(app, args.rps, args.models)
            if args.esc:
                audio(app, args.esc)
            send(app, b"\0")
        except Exception:
            app.kill()
            raise
        if app.wait(timeout=10) != 0:
            raise RuntimeError("GestureTests failed")


if __name__ == "__main__":
    main()
