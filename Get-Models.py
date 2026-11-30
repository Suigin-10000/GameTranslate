"""Install the model files used by a locally built copy of GameTranslate."""

import argparse
import hashlib
import shutil
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.request import urlopen
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parent
HY = "Hy-MT2-1.8B-Q4_K_M.gguf"
HY_HASH = "dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699"
ARGOS_HASH = "16300cc4eaa85320520cabcf433b63d01be40ef6966251de72043a083408f716"
OCR_WHEEL_HASH = "971d7d5f223a7a808662229df1ef69893809d8457d834e6373d3854bc1782cbf"
OCR_HASHES = {
    "ch_PP-OCRv4_det_infer.onnx": "d2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9",
    "ch_PP-OCRv4_rec_infer.onnx": "48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b",
    "ch_ppocr_mobile_v2.0_cls_infer.onnx": "e47acedf663230f8863ff1ab0e64dd2d82b838fceb5957146dab185a89d6215c",
}
ARGOS_FILES = ("README.md", "metadata.json", "sentencepiece.model",
               "model/model.bin", "model/shared_vocabulary.txt")


def verify(path, expected):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(block)
    if digest.hexdigest() != expected:
        raise ValueError(f"Unexpected SHA-256 for {path.name}")


def download(url, destination):
    print(f"Downloading {destination.name}", flush=True)
    with urlopen(url, timeout=60) as response, destination.open("wb") as out:
        shutil.copyfileobj(response, out, 1024 * 1024)
    return destination


def install_models(data, work, hymt=None, argos=None, wheel=None):
    if not hymt:
        hymt = download("https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/resolve/main/" + HY, work / HY)
    if not argos:
        argos = download("https://argos-net.com/v1/translate-en_ja-1_1.argosmodel", work / "en-ja.argosmodel")
    if not wheel:
        subprocess.run([sys.executable, "-m", "pip", "--isolated", "download", "--no-deps",
                        "--only-binary=:all:", "--index-url", "https://pypi.org/simple",
                        "--dest", str(work), "rapidocr-onnxruntime==1.4.4"], check=True)
        wheel = next(work.glob("rapidocr_onnxruntime-1.4.4-*.whl"))
    verify(hymt, HY_HASH)
    verify(argos, ARGOS_HASH)
    verify(wheel, OCR_WHEEL_HASH)

    with ZipFile(argos) as archive:
        for name in ARGOS_FILES:
            target = data / "model" / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(archive.read("en_ja/" + name))

    ocr = data / "ocr"
    ocr.mkdir(parents=True, exist_ok=True)
    with ZipFile(wheel) as archive:
        for name, expected in OCR_HASHES.items():
            content = archive.read("rapidocr_onnxruntime/models/" + name)
            if hashlib.sha256(content).hexdigest() != expected:
                raise ValueError(f"Unexpected SHA-256 for {name}")
            (ocr / name).write_bytes(content)
    for name in ("MODEL_LICENSES.md", "LICENSE-Apache-2.0.txt"):
        shutil.copyfile(ROOT / "notices" / name, ocr / name)
    ai = data / "ai"
    ai.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(hymt, ai / HY)
    for name in ("LICENSE-Hy-MT2.txt", "LICENSE-llama.cpp.txt"):
        shutil.copyfile(ROOT / "notices" / name, ai / name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("data", type=Path)
    parser.add_argument("--hymt", type=Path)
    parser.add_argument("--argos", type=Path)
    parser.add_argument("--wheel", type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(dir=args.data.resolve().parent) as temporary:
        install_models(args.data.resolve(), Path(temporary), args.hymt, args.argos, args.wheel)
