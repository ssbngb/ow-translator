"""Run CPU OCR on the exported WPF frames; labels are only read by the C# scorer."""
import argparse
import json
import os
import re
import sys
from pathlib import Path
from time import perf_counter

import cv2
import numpy as np


def easy(root, threads):
    os.environ["EASYOCR_MODULE_PATH"] = str(root / "easy")
    import easyocr
    import torch

    torch.set_num_threads(threads)
    readers = {
        lang: easyocr.Reader([lang, "en"], gpu=False, detector=lang == "ko", verbose=False)
        for lang in ("ko", "ja", "ch_sim")
    }

    def infer(image, languages):
        horizontal, free = readers["ko"].detect(image)
        gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
        outputs = []
        for lang in languages:
            rows = readers[lang].recognize(gray, horizontal[0], free[0], reformat=False)
            outputs.append([(np.asarray(box), text, float(score)) for box, text, score in rows])
        return outputs

    return list(readers), infer


def paddle(root, threads, mkldnn):
    os.environ["PADDLE_PDX_CACHE_HOME"] = str(root / "paddle")
    os.environ["PADDLE_PDX_MODEL_SOURCE"] = "BOS"
    os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
    from paddleocr import TextDetection, TextRecognition

    options = dict(device="cpu", cpu_threads=threads, enable_mkldnn=mkldnn)
    detector = TextDetection(model_name="PP-OCRv5_mobile_det", **options)
    readers = {
        lang: TextRecognition(model_name=model, **options)
        for lang, model in [("ko", "korean_PP-OCRv5_mobile_rec"), ("ch", "PP-OCRv5_mobile_rec")]
    }

    def infer(image, languages):
        result = next(iter(detector.predict(image, limit_side_len=960, limit_type="max")))
        boxes = []
        crops = []
        for polygon in result["dt_polys"]:
            x, y, w, h = cv2.boundingRect(np.asarray(polygon, dtype=np.float32))
            crop = image[max(0, y):y+h, max(0, x):x+w]
            if crop.size:
                boxes.append(np.asarray(polygon))
                crops.append(crop.copy())
        if not crops:
            return [[] for _ in languages]
        outputs = []
        for lang in languages:
            rows = readers[lang].predict(crops, batch_size=6)
            outputs.append([(box, row["rec_text"], float(row["rec_score"]))
                            for box, row in zip(boxes, rows, strict=True)])
        return outputs

    return list(readers), infer


def pick(outputs, route=False):
    def rank(item):
        _, text, score = item
        if not route:
            return score
        body = re.split("[:：]", text, maxsplit=1)[-1].strip()
        return bool(body), score

    rows = []
    for choices in zip(*outputs, strict=True):
        box, text, score = max(choices, key=rank)
        if text.strip():
            rows.append(dict(Text=text, Score=score, Left=float(box[:, 0].min()),
                             Top=float(box[:, 1].min()), Right=float(box[:, 0].max()),
                             Bottom=float(box[:, 1].max())))
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("engine", choices=["easy", "paddle"])
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--mkldnn", action="store_true", help="Enable Paddle CPU acceleration")
    parser.add_argument("--mixed-only", action="store_true")
    parser.add_argument("--prefer-body", action="store_true")
    parser.add_argument("--paddle322", action="store_true", help="Load the isolated 3.2.2 runtime")
    parser.add_argument("--scale", type=float, default=1.5)
    parser.add_argument("--fixtures", type=Path, default=Path("dist/ocr-fixtures"))
    args = parser.parse_args()
    frames = [cv2.imread(str(args.fixtures / f"frame-{i:02}.png")) for i in range(14)]
    if not all(image is not None and image.shape == (180, 600, 3) for image in frames):
        raise ValueError("Export the 14 WPF chat frames first")
    root = Path("dist/ocr-bench").resolve()
    root.mkdir(parents=True, exist_ok=True)
    if args.engine == "easy":
        languages, infer = easy(root, args.threads)
    else:
        if args.paddle322:
            sys.path.insert(0, str(Path("dist/ocrpy/paddle322").resolve()))
            import torch  # Load PyTorch's Windows DLLs before Paddle when sharing this venv.
            import paddle as runtime
            if runtime.__version__ != "3.2.2":
                raise RuntimeError("Install paddlepaddle==3.2.2 under dist/ocrpy/paddle322")
        languages, infer = paddle(root, args.threads, args.mkldnn)
    groups = [] if args.mixed_only else [[lang] for lang in languages]
    for group in groups + [languages]:
        def read(image):
            resized = cv2.resize(image, None, fx=args.scale, fy=args.scale)
            return pick(infer(resized, group), args.prefer_body)

        read(frames[0])
        samples, results = [], []
        for frame in frames:
            start = perf_counter()
            results.append(read(frame))
            samples.append(1000 * (perf_counter() - start))
        name = f"{args.engine}-{'+'.join(group)}-{args.scale}x-{args.threads}t"
        if args.engine == "paddle" and args.mkldnn:
            name += "-mkldnn"
        if args.engine == "paddle" and args.paddle322:
            name += "-322"
        if args.prefer_body:
            name += "-body"
        report = dict(Name=name, Scale=args.scale, Milliseconds=samples, Frames=results)
        (root / (name + ".json")).write_text(json.dumps(report, ensure_ascii=False), encoding="utf-8")
        print(name, "boxes", sum(map(len, results)), "P50/P95 ms",
              np.round(np.percentile(samples, [50, 95], method="inverted_cdf"), 1), flush=True)


if __name__ == "__main__":
    main()
