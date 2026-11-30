"""Persistent local Hy-MT2 worker. Transport is two anonymous pipes."""
import queue
import re
import struct
import subprocess
import threading
import unicodedata
from collections import Counter
from pathlib import Path
from time import perf_counter


def literal_counts(text):
    text = unicodedata.normalize("NFKC", text).translate(str.maketrans("‐‑‒–−", "-----"))
    codes = re.compile(r"(?<![A-Za-z0-9])(?:[A-Za-z]+-?\d[A-Za-z0-9]*|\d+[A-Z][A-Z0-9]+)(?:-[A-Za-z0-9]+)*")
    numbers = re.findall(r"(?<![A-Za-z0-9])[-+]?\d+(?:[.,:/-]\d+)*", codes.sub(" ", text))
    return Counter(codes.findall(text) + numbers)


def literal_values(text):
    return set(literal_counts(text))


def paragraphs(text):
    return [part.strip() for part in re.split(r"\n\s*\n", text.strip()) if part.strip()]


def translation_prompt(source, background=""):
    instruction = (
        "Translate the following text into natural Japanese. Output only the translation. "
        "Choose ambiguous word meanings to fit the situation. Preserve who does what, negation, "
        "digits, units and item codes as written. Keep unfamiliar names as written. "
        "Preserve the paragraph breaks."
    )
    body = instruction + "\n\n" + source
    if background:
        body = ("[Background Information]\n" + background + "\n"
                "Use the background to understand the source; translate only the Source Text.\n"
                + instruction + "\n[Source Text]\n" + source)
    body = body.replace("<", "\uff1c").replace("\uff5c", "|")
    return ("<\uff5chy_begin\u2581of\u2581sentence\uff5c><\uff5chy_User\uff5c>"
            + body + "<\uff5chy_Assistant\uff5c>").encode("utf-8")


def finalized_translation(source, text):
    text = text.strip().removesuffix("[end of text]").strip()
    expected = len(paragraphs(source))
    parts = paragraphs(text)
    if len(parts) < expected:
        parts = [line.strip() for line in text.splitlines() if line.strip()]
    if (text == source or len(text) > max(30, len(source) * 2) or len(parts) != expected
            or literal_counts(source) != literal_counts(text)
            or any(not any("\u3040" <= char <= "\u9fff" for char in part) for part in parts)):
        return ""
    return "\n\n".join(parts)


class LocalAi:
    def __init__(self):
        self.directory = Path(__file__).with_name("ai")
        self.pending = queue.Queue(maxsize=1)
        self.results = queue.Queue()
        self.stop = threading.Event()
        self.warmup = threading.Event()
        self.ready = threading.Event()
        self.process = None
        self.failed = False
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def submit(self, key, tasks):
        if self.failed:
            return
        try:
            self.pending.get_nowait()
        except queue.Empty:
            pass
        self.pending.put_nowait((key, tasks))

    def receive(self):
        while True:
            try:
                yield self.results.get_nowait()
            except queue.Empty:
                return

    def start(self):
        self.process = subprocess.Popen(
            [str(self.directory / "GameTranslateAI.exe")], cwd=self.directory,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            creationflags=subprocess.CREATE_NO_WINDOW,
        )
        if self.stop.is_set():
            self.process.terminate()
            raise OSError("AI process stopped")
        if self.read_size() != 0xFFFFFFFF:
            raise OSError("AI process failed to start")

    def read_size(self):
        data = self.process.stdout.read(4)
        if len(data) != 4:
            raise OSError("AI connection closed")
        return struct.unpack("<I", data)[0]

    def translate(self, source, background=""):
        if len(source) > 2200:
            return ""
        prompt = translation_prompt(source, background)
        if len(prompt) > 8192:
            return ""
        self.process.stdin.write(struct.pack("<I", len(prompt)) + prompt)
        self.process.stdin.flush()
        size = self.read_size()
        if size > 16384:
            raise OSError("Invalid AI reply")
        data = self.process.stdout.read(size)
        if len(data) != size:
            raise OSError("AI connection closed")
        return finalized_translation(source, data.decode("utf-8"))

    def run(self):
        try:
            while not self.stop.is_set():
                if self.warmup.is_set() and self.process is None:
                    self.start()
                    self.ready.set()
                try:
                    key, tasks = self.pending.get(timeout=.04)
                except queue.Empty:
                    continue
                if not tasks:
                    continue
                if self.process is None:
                    self.start()
                    self.ready.set()
                for source, background in tasks:
                    if self.stop.is_set() or not self.pending.empty():
                        break
                    text = self.translate(source, background)
                    self.results.put((key, source, text, perf_counter()))
        except (OSError, UnicodeError, ValueError):
            self.failed = True
        finally:
            self.close_process()

    def close_process(self):
        process = self.process
        if process is not None and process.poll() is None:
            process.terminate()

    def close(self):
        self.stop.set()
        self.close_process()
        self.thread.join(timeout=1.5)
