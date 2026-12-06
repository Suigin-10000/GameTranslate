"""Local window capture, OCR and translation. Stdio carries app messages only."""
import ctypes
from ctypes import wintypes
import json
import math
import mmap
import struct
import os
import re
import sys
import threading
from collections import OrderedDict
from difflib import SequenceMatcher
from pathlib import Path
from time import perf_counter

sys.path[:0] = [str(Path(__file__).with_name("vendor")), str(Path(__file__).parent)]

import ctranslate2
import cv2
import numpy
import sentencepiece
from rapidocr_onnxruntime import RapidOCR
from windows_capture import WindowsCapture
from LocalAi import LocalAi, literal_counts, literal_values


output_lock = threading.Lock()


def qpc_offset():
    counter, frequency = ctypes.c_longlong(), ctypes.c_longlong()
    ctypes.windll.kernel32.QueryPerformanceFrequency(ctypes.byref(frequency))
    ctypes.windll.kernel32.QueryPerformanceCounter(ctypes.byref(counter))
    return counter.value / frequency.value - perf_counter()


QPC_OFFSET = qpc_offset()


def send(kind, **payload):
    with output_lock:
        print(json.dumps(dict(kind=kind, **payload), ensure_ascii=True), flush=True)


def text_length(text):
    return sum(not char.isspace() for char in text)


class Translation:
    def __init__(self):
        model = Path(__file__).with_name("model")
        ocr = model.with_name("ocr")
        model_paths = {}
        if ocr.is_dir():
            model_paths = dict(det_model_path=str(ocr / "ch_PP-OCRv4_det_infer.onnx"),
                               rec_model_path=str(ocr / "ch_PP-OCRv4_rec_infer.onnx"),
                               cls_model_path=str(ocr / "ch_ppocr_mobile_v2.0_cls_infer.onnx"))
        self.ocr = RapidOCR(intra_op_num_threads=4, inter_op_num_threads=1,
                            max_side_len=1280, det_limit_type="max", det_limit_side_len=1280, **model_paths)
        self.tokenizer = sentencepiece.SentencePieceProcessor(
            model_proto=(model / "sentencepiece.model").read_bytes())
        self.engine = ctranslate2.Translator("model/model", device="cpu",
                                             compute_type="int8", intra_threads=2)

        self.cache = OrderedDict()
        self.glyph_cache = OrderedDict()

    def translate(self, texts):
        missing = list(dict.fromkeys(text for text in texts if text not in self.cache))
        chunks = []
        lengths = []
        for text in missing:
            paragraphs = []
            for paragraph in text.split("\n\n"):
                pieces = []
                current = []
                for sentence in re.split(r"(?<=[.!?])\s+", paragraph):
                    words = sentence.split()
                    if current and len(current) + len(words) > 70:
                        pieces.append(" ".join(current))
                        current = []
                    while len(words) > 70:
                        pieces.append(" ".join(words[:70]))
                        words = words[70:]
                    current.extend(words)
                if current:
                    pieces.append(" ".join(current))
                paragraphs.append(len(pieces))
                chunks.extend(pieces)
            lengths.append(paragraphs)
        if chunks:
            tokens = [self.tokenizer.encode(text, out_type=str) for text in chunks]
            results = iter(self.engine.translate_batch(
                tokens, beam_size=1, max_input_length=192, max_decoding_length=144))
            for text, paragraphs in zip(missing, lengths):
                translated = "\n\n".join("".join(
                    self.tokenizer.decode(next(results).hypotheses[0]).strip() for _ in range(count)
                ) for count in paragraphs)
                if len(translated) > max(24, len(text) * 2) or len(set(translated)) < 3:
                    translated = ""
                self.cache[text] = translated
        output = []
        for text in texts:
            self.cache.move_to_end(text)
            output.append(self.cache[text])
        while len(self.cache) > 512:
            self.cache.popitem(last=False)
        return output

    def read(self, image, top, region=None, quick=False):
        h, w = image.shape[:2]
        left, upper, right, bottom = pixel_region(region, w, h) if region else (0, int(h * top), w, h)
        original = image[upper:bottom, left:right]
        offset = numpy.array((left, upper), dtype=numpy.float32)
        if quick:
            quick_lines = flat_caption_lines(original, single_complete=True)
            if quick_lines:
                boxes = self.recognize(original, [line + offset for line in quick_lines], w, h, left, upper)
                if boxes:
                    return boxes
        oh, ow = original.shape[:2]
        scale = min(1, 1280 / max(ow, oh))
        detector_image = original if scale == 1 else cv2.resize(
            original, (max(1, round(ow * scale)), max(1, round(oh * scale))), interpolation=cv2.INTER_AREA)
        lines = [line + offset for line in self.locate(detector_image, ow, oh)]
        return self.recognize(original, lines, w, h, left, upper)

    def locate(self, detector_image, width, height):
        detected, _ = self.ocr.auto_text_det(detector_image)
        if detected is None:
            return []
        dh, dw = detector_image.shape[:2]
        factor = numpy.array([width / dw, height / dh], dtype=numpy.float32)
        lines = []
        for corners in detected:
            native = numpy.asarray(corners, dtype=numpy.float32) * factor
            xs, ys = native[:, 0], native[:, 1]
            if min(max(xs) - min(xs), max(ys) - min(ys)) < 3:
                continue
            lines.append(native)
        return lines

    def recognize(self, image, lines, w, h, offset_x, offset_y):
        if not lines:
            return []
        regions = []
        times = []
        offset = numpy.array([offset_x, offset_y], dtype=numpy.float32)
        # Detection locates the text; all recognized glyphs come from the original frame.
        crops = self.ocr.get_crop_img_list(image, [line - offset for line in lines])
        keys = [(crop.shape, hash(crop.tobytes())) for crop in crops]
        unseen = {key: crop for key, crop in zip(keys, crops) if key not in self.glyph_cache}
        if unseen:
            records, _ = self.ocr.text_rec(list(unseen.values()), False)
            self.glyph_cache.update(zip(unseen, records))
        records = [self.glyph_cache[key] for key in keys]
        for key in keys:
            self.glyph_cache.move_to_end(key)
        while len(self.glyph_cache) > 1024:
            self.glyph_cache.popitem(last=False)
        for corners, (raw, score) in zip(lines, records):
            text = " ".join(raw.split())
            xs, ys = corners[:, 0], corners[:, 1]
            bounds = {
                "x": float(max(0, min(xs))) / w, "y": float(max(0, min(ys))) / h,
                "w": float(max(xs) - min(xs)) / w, "h": float(max(ys) - min(ys)) / h,
            }
            if score >= .65 and re.fullmatch(r"\d{1,2}:\d{2}", text):
                times.append(bounds)
                continue
            letters = [char for char in text if char.isalpha()]
            latin = sum(char.isascii() for char in letters)
            if score < .68 or latin < 2 or len(text) > 260 or latin < len(letters) * .88:
                continue
            regions.append(dict(bounds, raw=text))
        local = [dict(box, x=(box["x"] * w - offset_x) / image.shape[1],
                      y=(box["y"] * h - offset_y) / image.shape[0],
                      w=box["w"] * w / image.shape[1], h=box["h"] * h / image.shape[0]) for box in regions]
        grouped = merge_messages(merge_paragraphs(local, image), image)
        def full_bounds(bounds):
            return dict(x=(bounds["x"] * image.shape[1] + offset_x) / w,
                        y=(bounds["y"] * image.shape[0] + offset_y) / h,
                        w=bounds["w"] * image.shape[1] / w, h=bounds["h"] * image.shape[0] / h)

        return [dict(box, source=full_bounds(box["source"]) if "source" in box else None,
                     x=(box["x"] * image.shape[1] + offset_x) / w,
                     y=(box["y"] * image.shape[0] + offset_y) / h,
                     w=box["w"] * image.shape[1] / w, h=box["h"] * image.shape[0] / h,
                     stamp=next((clock for clock in times
                         if (box["x"] * image.shape[1] + offset_x) / w + box["w"] * image.shape[1] / w * .65 <= clock["x"]
                         and (box["y"] * image.shape[0] + offset_y) / h + box["h"] * image.shape[0] / h * .60 <= clock["y"]
                         and clock["x"] + clock["w"] <= ((box["x"] + box["w"]) * image.shape[1] + offset_x) / w
                         and clock["y"] + clock["h"] <= ((box["y"] + box["h"]) * image.shape[0] + offset_y) / h), None))
                for box in grouped]


def different_panel(image, a, b):
    if image is None:
        return False
    height, width = image.shape[:2]
    left = int(min(a["x"], b["x"]) * width)
    if left >= 4:
        samples = []
        for box in (a, b):
            top = int((box["y"] + box["h"] * .2) * height)
            bottom = int((box["y"] + box["h"] * .8) * height)
            stripe = image[top:bottom, max(0, left - 12):left - 2]
            if stripe.size:
                samples.append(numpy.median(stripe.reshape(-1, 3), axis=0))
        if len(samples) == 2 and max(abs(samples[0] - samples[1])) > 30:
            return True
    top = max(0, int((a["y"] + a["h"]) * height))
    bottom = min(height, int(b["y"] * height))
    right = int(min(a["x"] + a["w"], b["x"] + b["w"]) * width)
    band = image[top:bottom, left:right:4]
    if band.shape[0] < 3 or band.shape[1] < 8:
        return False
    rail = numpy.abs(numpy.diff(band.astype(numpy.int16), axis=0)).max(axis=2)
    return bool(numpy.any(numpy.mean(rail > 44, axis=1) > .72))


def merge_paragraphs(regions, image=None):
    groups = []
    for line in sorted(regions, key=lambda box: (box["y"], box["x"])):
        match = None
        best = 1.0
        for group, last in groups:
            gap = line["y"] - (last["y"] + last["h"])
            height = max(line["h"], last["h"])
            indent = abs(line["x"] - group["x"])
            if not (-height * .12 <= gap <= height * .92 and indent < .018):
                continue
            if not (.68 <= line["h"] / max(.0001, last["h"]) <= 1.5):
                continue
            if last["raw"].endswith((".", "?", "!")) and (
                gap > height * .52 or last["w"] < group["w"] * .54 or len(line["raw"].split()) == 1
            ):
                continue
            if different_panel(image, last, line) or len(group["raw"]) + len(line["raw"]) > 640:
                continue
            score = indent + abs(gap)
            if score < best:
                match, best = group, score
        if match is None:
            groups.append((dict(line, first_height=line["h"], last_height=line["h"], source_lines=1), line))
            continue
        for index, (group, _) in enumerate(groups):
            if group is match:
                groups[index] = (group, line)
                break
        right = max(match["x"] + match["w"], line["x"] + line["w"])
        bottom = max(match["y"] + match["h"], line["y"] + line["h"])
        match["x"] = min(match["x"], line["x"])
        match["w"] = right - match["x"]
        match["h"] = bottom - match["y"]
        match["raw"] += " " + line["raw"]
        match["source_lines"] += 1
        match["last_height"] = line["h"]
    return [group for group, _ in groups]


def shared_message_surface(image, before, after):
    height, width = image.shape[:2]
    left = round(min(before["x"], after["x"]) * width)
    right = round(min(before["x"] + before["w"], after["x"] + after["w"]) * width)
    top = round((before["y"] + before["h"]) * height)
    bottom = round(after["y"] * height)
    if left < 4 or bottom - top < 2 or right - left < 40 or different_panel(image, before, after):
        return False
    margin = image[max(0, top - 4):min(height, bottom + 5), max(0, left - 15):left - 2]
    gap = image[top + 1:bottom - 1, left:right:3]
    if not gap.size or not margin.size:
        return False
    background = numpy.median(margin.reshape(-1, 3), axis=0)
    # A continuous surface through the blank row supports a paragraph break inside a message.
    return (numpy.mean(numpy.max(numpy.abs(margin - background), axis=2) <= 23) > .85
            and numpy.mean(numpy.max(numpy.abs(gap - background), axis=2) <= 23) > .80)


def message_panel(image, paragraph, known):
    height, width = image.shape[:2]
    x, y, w, h = (paragraph[key] for key in ("x", "y", "w", "h"))
    for panel in known:
        left, top, right, bottom = panel
        if left <= x and top <= y and right >= x + w and bottom >= y + h:
            return panel
    seed_x = int(x * width) - max(2, round(min(9, h * height * .26)))
    seed_y = min(height - 1, int((y + min(h, .025) * .5) * height))
    if seed_x < 1 or len(paragraph["raw"]) < 20:
        return None
    mask = numpy.zeros((height + 2, width + 2), numpy.uint8)
    tolerance = (10, 10, 10)
    area, _, _, (left, top, pw, ph) = cv2.floodFill(image, mask, (seed_x, seed_y), (0, 0, 0),
        tolerance, tolerance, 4 | cv2.FLOODFILL_FIXED_RANGE | cv2.FLOODFILL_MASK_ONLY)
    right, bottom = left + pw, top + ph
    distinct_edges = int(left > 1) + int(top > 1) + int(right < width - 1) + int(bottom < height - 1)
    if distinct_edges < 2 or pw < 45 or ph < 18 or area < pw * ph * .68:
        return None
    panel = (left / width, top / height, right / width, bottom / height)
    if panel[0] <= x and panel[1] <= y and panel[2] >= x + w and panel[3] >= y + h:
        known.append(panel)
        return panel
    return None


def merge_messages(paragraphs, image):
    messages = []
    panels = []
    height, width = image.shape[:2]
    scale = min(1, 640 / max(height, width))
    panel_image = image if scale == 1 else cv2.resize(image,
        (max(1, round(width * scale)), max(1, round(height * scale))), interpolation=cv2.INTER_AREA)
    for paragraph in paragraphs:
        panel = message_panel(panel_image, paragraph, panels)
        first = paragraph.get("first_height", paragraph["h"])
        candidate = None
        nearest = float("inf")
        for message, before in messages:
            gap = paragraph["y"] - (before["y"] + before["h"])
            line = max(first, before.get("last_height", before["h"]))
            same_panel = panel is not None and panel == message["panel"]
            if not (0 < gap <= line * (3.5 if same_panel else 1.85) and gap < nearest):
                continue
            if abs(paragraph["x"] - before["x"]) * width > max(5, line * height * .6):
                continue
            if len(message["raw"]) + len(paragraph["raw"]) > 2200:
                continue
            if (panel is not None and message["panel"] is not None and not same_panel
                    or not shared_message_surface(image, before, paragraph)):
                continue
            candidate = message
            nearest = gap
        if candidate is None:
            messages.append([dict(paragraph, panel=panel), paragraph])
        else:
            right = max(candidate["x"] + candidate["w"], paragraph["x"] + paragraph["w"])
            candidate["x"] = min(candidate["x"], paragraph["x"])
            candidate["w"] = right - candidate["x"]
            candidate["h"] = paragraph["y"] + paragraph["h"] - candidate["y"]
            candidate["raw"] += "\n\n" + paragraph["raw"]
            candidate["source_lines"] = candidate.get("source_lines", 1) + paragraph.get("source_lines", 1)
            if candidate["panel"] is None:
                candidate["panel"] = panel
            for item in messages:
                if item[0] is candidate:
                    item[1] = paragraph
                    break
    for message, _ in messages:
        message.pop("first_height", None)
        message.pop("last_height", None)
        panel = message.pop("panel")
        if panel is not None and len(message["raw"]) >= 55:
            neighbors = sum(1 for other, _ in messages if other is not message and
                panel[0] <= other["x"] < panel[2] and panel[1] <= other["y"] < panel[3])
            if neighbors == 0:
                left, top, right, bottom = panel
                px = min(width - 1, int(left * width) + 4)
                stripe = image[int(top * height) + 3:max(int(top * height) + 4, int(bottom * height) - 3), px:px+2]
                channels = numpy.median(stripe.reshape(-1, 3), axis=0) if stripe.size else [12, 22, 13]
                blue, green, red = [int(min(value, 112)) & ~3 for value in channels]
                message["source"] = {key: message[key] for key in ("x", "y", "w", "h")}
                message.update(x=left, y=top, w=right-left, h=bottom-top, anchored=True,
                               paper=(red << 16) | (green << 8) | blue)
    return [message for message, _ in messages]


user32 = ctypes.WinDLL("user32", use_last_error=True)
dwmapi = ctypes.WinDLL("dwmapi")
user32.GetClientRect.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.RECT))
user32.GetWindowRect.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.RECT))
user32.ClientToScreen.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.POINT))
dwmapi.DwmGetWindowAttribute.argtypes = (wintypes.HWND, wintypes.DWORD,
                                        ctypes.c_void_p, wintypes.DWORD)


def client_pixels(hwnd, image):
    client = wintypes.RECT()
    origin = wintypes.POINT()
    if not user32.GetClientRect(hwnd, ctypes.byref(client)) or not user32.ClientToScreen(hwnd, ctypes.byref(origin)):
        return image
    height, width = image.shape[:2]
    if (width, height) == (client.right, client.bottom):
        return image
    outer = wintypes.RECT()
    for exact_frame in (True, False):
        if exact_frame:
            if dwmapi.DwmGetWindowAttribute(hwnd, 9, ctypes.byref(outer), ctypes.sizeof(outer)) != 0:
                continue
        elif not user32.GetWindowRect(hwnd, ctypes.byref(outer)):
            continue
        if (outer.right - outer.left, outer.bottom - outer.top) != (width, height):
            continue
        x, y = origin.x - outer.left, origin.y - outer.top
        right, bottom = min(width, x + client.right), min(height, y + client.bottom)
        if right > max(0, x) and bottom > max(0, y):
            return image[max(0, y):bottom, max(0, x):right]
    return image


user32.GetForegroundWindow.restype = wintypes.HWND
user32.IsWindow.argtypes = (wintypes.HWND,)


def usable_image(image):
    return image.size > 0 and bool(numpy.any(image[::16, ::16] > 5))


gdi32 = ctypes.WinDLL("gdi32", use_last_error=True)


class BitmapInfo(ctypes.Structure):
    _fields_ = [("size", wintypes.DWORD), ("width", wintypes.LONG), ("height", wintypes.LONG),
                ("planes", wintypes.WORD), ("bits", wintypes.WORD), ("compression", wintypes.DWORD),
                ("image_size", wintypes.DWORD), ("x_pixels", wintypes.LONG), ("y_pixels", wintypes.LONG),
                ("colors", wintypes.DWORD), ("important", wintypes.DWORD)]


def native_call(dll, name, result, *arguments):
    function = getattr(dll, name)
    function.argtypes = arguments
    function.restype = result
    return function


HANDLE = wintypes.HANDLE
get_dc = native_call(user32, "GetDC", HANDLE, wintypes.HWND)
release_dc = native_call(user32, "ReleaseDC", ctypes.c_int, wintypes.HWND, HANDLE)
create_dc = native_call(gdi32, "CreateCompatibleDC", HANDLE, HANDLE)
delete_dc = native_call(gdi32, "DeleteDC", wintypes.BOOL, HANDLE)
delete_object = native_call(gdi32, "DeleteObject", wintypes.BOOL, HANDLE)
select_object = native_call(gdi32, "SelectObject", HANDLE, HANDLE, HANDLE)
create_bitmap = native_call(gdi32, "CreateDIBSection", HANDLE, HANDLE, ctypes.POINTER(BitmapInfo),
                            wintypes.UINT, ctypes.POINTER(ctypes.c_void_p), HANDLE, wintypes.DWORD)
blit = native_call(gdi32, "BitBlt", wintypes.BOOL, HANDLE, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                   ctypes.c_int, HANDLE, ctypes.c_int, ctypes.c_int, wintypes.DWORD)
gdi_flush = native_call(gdi32, "GdiFlush", wintypes.BOOL)


class DesktopRegion:
    def __init__(self):
        self.desktop = get_dc(None)
        self.canvas = create_dc(self.desktop) if self.desktop else None
        self.bitmap = self.previous = None
        self.pixels = None
        self.size = (0, 0)

    def capture(self, hwnd):
        if not self.canvas or user32.GetForegroundWindow() != hwnd:
            return None
        bounds = wintypes.RECT()
        origin = wintypes.POINT()
        if not user32.GetClientRect(hwnd, ctypes.byref(bounds)) or not user32.ClientToScreen(hwnd, ctypes.byref(origin)):
            return None
        width, height = bounds.right, bounds.bottom
        if width < 32 or height < 24:
            return None
        if (width, height) != self.size:
            self.clear_bitmap()
            info = BitmapInfo(ctypes.sizeof(BitmapInfo), width, -height, 1, 32)
            pointer = ctypes.c_void_p()
            self.bitmap = create_bitmap(self.desktop, ctypes.byref(info), 0, ctypes.byref(pointer), None, 0)
            if not self.bitmap or not pointer.value:
                return None
            self.previous = select_object(self.canvas, self.bitmap)
            self.pixels = (ctypes.c_ubyte * (width * height * 4)).from_address(pointer.value)
            self.size = (width, height)
        if not blit(self.canvas, 0, 0, width, height, self.desktop, origin.x, origin.y, 0x00CC0020):
            return None
        gdi_flush()
        if user32.GetForegroundWindow() != hwnd:
            return None
        return cv2.cvtColor(numpy.frombuffer(self.pixels, dtype=numpy.uint8).reshape(height, width, 4),
                            cv2.COLOR_BGRA2BGR)

    def clear_bitmap(self):
        if self.bitmap:
            if self.previous:
                select_object(self.canvas, self.previous)
            delete_object(self.bitmap)
            self.bitmap = self.previous = None
            self.size = (0, 0)

    def close(self):
        self.clear_bitmap()
        if self.canvas:
            delete_dc(self.canvas)
        if self.desktop:
            release_dc(None, self.desktop)


def record_sample(source, now):
    source.samples.append(now)
    if now - source.samples[0] >= 1:
        source.fps = round((len(source.samples) - 1) / (now - source.samples[0]))
        source.samples = [now]


class Capture:
    def __init__(self, hwnd, settings):
        self.hwnd = hwnd
        self.settings = settings
        self.native_frame = None
        self.native_stale = False
        self.fallback = None
        self.started = perf_counter()
        self.closed = False
        self.fps = 0
        self.samples = []
        self.last_frame = 0.0
        self.source = WindowsCapture(window_hwnd=hwnd, cursor_capture=False)
        self.source.event(self.on_frame_arrived)
        self.source.event(self.on_closed)
        self.control = self.source.start_free_threaded()

    def on_frame_arrived(self, frame, control):
        now = perf_counter()
        if not self.closed and now - self.last_frame >= 1 / self.settings[3] - .002:
            self.last_frame = now
            image = client_pixels(self.hwnd, frame.frame_buffer)
            if usable_image(image[:, :, :3]):
                self.native_frame = (now, cv2.cvtColor(image, cv2.COLOR_BGRA2BGR))
                record_sample(self, now)

    def check_capture(self):
        now = perf_counter()
        native = self.native_frame
        self.native_stale = now - (native[0] if native else self.started) >= 1.5
        slow = now - self.started >= 2.5 and 0 < self.fps < max(8, self.settings[3] * .45)
        needs_fallback = user32.GetForegroundWindow() == self.hwnd and (self.native_stale or slow)
        if needs_fallback and self.fallback is None and not self.closed:
            self.fallback = WindowFallback(self.hwnd, self.settings, notify=False)
            if self.closed:
                self.fallback.stop()
        elif not needs_fallback and self.fallback is not None:
            self.fallback.stop()
            self.fallback = None
        if self.fallback is not None:
            self.fallback.settings = self.settings

    @property
    def frame(self):
        fallback = self.fallback
        if fallback is not None and (self.native_stale or fallback.fps > self.fps):
            return fallback.frame or self.native_frame
        return self.native_frame

    def on_closed(self):
        if not self.closed:
            self.closed = True
            send("closed", revision=self.settings[0])

    def stop(self):
        self.closed = True
        if self.fallback is not None:
            self.fallback.stop()
        try:
            if not self.control.is_finished():
                self.control.stop()
        except (RuntimeError, OSError) as error:
            # The target may close after is_finished() and before stop().
            print("Capture stop:", error, file=sys.stderr, flush=True)


class WindowFallback:
    """Read the foreground game client or the selected window when available."""

    def __init__(self, hwnd, settings, notify=True):
        self.hwnd = hwnd
        self.settings = settings
        self.notify = notify
        self.fps = 0
        self.samples = []
        self.frame = None
        self.closed = False
        self.stopping = threading.Event()
        self.thread = threading.Thread(target=self.read_window, daemon=True)
        self.thread.start()

    def read_window(self):
        desktop = DesktopRegion()
        try:
            while not self.stopping.is_set() and user32.IsWindow(self.hwnd):
                sampled = perf_counter()
                try:
                    image = desktop.capture(self.hwnd)
                    if image is not None and usable_image(image):
                        self.frame = (sampled, image)
                        record_sample(self, sampled)
                except (OSError, ValueError):
                    pass
                self.stopping.wait(max(0, 1 / self.settings[3] - (perf_counter() - sampled)))
        finally:
            desktop.close()
        if not self.closed and self.notify:
            self.closed = True
            send("closed", revision=self.settings[0])

    def stop(self):
        self.closed = True
        self.stopping.set()


INTERVALS = (.500, .333, .250, .200, .167, .125, .100, .080, .060, .045)


PREVIEW_WIDTH, PREVIEW_HEIGHT = 1280, 720
SLOT_BYTES = 8 + PREVIEW_WIDTH * PREVIEW_HEIGHT * 4
OCR_MAPPING_SIZE = 64 + 8192 * 4320 * 4


class GpuOcr:
    def __init__(self, tag):
        self.shared = mmap.mmap(-1, OCR_MAPPING_SIZE, tagname=tag)
        self.request = 0
        self.capture_time = 0
        self.read_seconds = 0

    def read(self, active, settings, stopping, kind, region=(0, 0, 0, 0)):
        started = perf_counter()
        self.request = self.request % 0x7FFFFFFF + 1
        struct.pack_into("<6i", self.shared, 4, settings[0], kind, *region)
        struct.pack_into("<i", self.shared, 0, self.request)
        deadline = perf_counter() + 1.2
        while not stopping.is_set() and not active.closed and active.settings == settings:
            if struct.unpack_from("<i", self.shared, 32)[0] == self.request:
                status, source_w, source_h, width, height = struct.unpack_from("<5i", self.shared, 36)
                if status <= 0 or min(width, height, source_w, source_h) <= 0:
                    return None
                if 64 + width * height * 4 > OCR_MAPPING_SIZE:
                    return None
                pixels = numpy.ndarray((height, width, 4), dtype=numpy.uint8, buffer=self.shared, offset=64)
                bgr = cv2.cvtColor(pixels, cv2.COLOR_BGRA2BGR)
                if kind == 1:
                    self.capture_time = struct.unpack_from("<q", self.shared, 56)[0] / 10000000
                self.read_seconds += perf_counter() - started
                return source_w, source_h, bgr
            if perf_counter() >= deadline:
                return None
            stopping.wait(.004)


class GpuSource:
    frame = None

    def __init__(self, settings):
        self.settings = settings
        self.closed = False

    def stop(self):
        self.closed = True


def normalized_region(value):
    if not isinstance(value, dict):
        return None
    try:
        x, y, w, h = (float(value[key]) for key in ("x", "y", "w", "h"))
    except (KeyError, TypeError, ValueError, OverflowError):
        return None
    if not all(map(math.isfinite, (x, y, w, h))) or not (0 <= x < 1 and 0 <= y < 1 and w > 0 and h > 0):
        return None
    return x, y, min(1., x + w), min(1., y + h)


def normalized_regions(values):
    if not isinstance(values, list):
        values = [values]
    return tuple(dict.fromkeys(region for region in map(normalized_region, values) if region is not None))


def pixel_region(region, width, height):
    left, top, right, bottom = region
    return int(left * width), int(top * height), math.ceil(right * width), math.ceil(bottom * height)


def text_region(lines, width, height, limit=None):
    corners = numpy.concatenate(lines)
    side = max(24, int(width * .08))
    vertical = max(12, int(height * .055))
    left = max(0, int(corners[:, 0].min()) - side)
    top = max(0, int(corners[:, 1].min()) - vertical)
    right = min(width, int(corners[:, 0].max()) + side)
    bottom = min(height, int(corners[:, 1].max()) + vertical)
    if limit:
        x0, y0, x1, y1 = pixel_region(limit, width, height)
        left, top, right, bottom = max(left, x0), max(top, y0), min(right, x1), min(bottom, y1)
    return left, top, right - left, bottom - top


def overlaps(box, region):
    left, top, right, bottom = region
    return box["x"] < right and box["x"] + box["w"] > left and box["y"] < bottom and box["y"] + box["h"] > top


def changed_region(previous, current, boxes):
    if previous is None or previous.shape != current.shape:
        return None
    height, width = current.shape[:2]
    delta = cv2.absdiff(previous, current)
    changed = cv2.inRange(delta, (0, 0, 0), (14, 14, 14))
    x, y, w, h = cv2.boundingRect(cv2.bitwise_not(changed))
    if w == 0 or h == 0:
        return 0, 0, 0, 0
    x0, y0, x1, y1 = max(0, x - 48), max(0, y - 28), min(width, x + w + 48), min(height, y + h + 28)
    area = (x0 / width, y0 / height, x1 / width, y1 / height)
    for box in boxes:
        if overlaps(box, area):
            x0 = max(0, min(x0, int(box["x"] * width) - 14))
            x1 = min(width, max(x1, int((box["x"] + box["w"]) * width) + 14))
            y0 = max(0, min(y0, int(box["y"] * height) - 14))
            y1 = min(height, max(y1, int((box["y"] + box["h"]) * height) + 14))
    expanded = (x0 / width, y0 / height, x1 / width, y1 / height)
    if any(overlaps(box, expanded) and not overlaps(box, area) for box in boxes):
        return None
    if (x1 - x0) * (y1 - y0) > width * height * .48:
        return None
    return x0, y0, x1, y1


def locate_screen(translation, detector, width, height, region=None, quick=False):
    dh, dw = detector.shape[:2]
    if region is None:
        region = (0, 0, dw, dh)
        if quick:
            gray = cv2.cvtColor(detector, cv2.COLOR_BGR2GRAY)
            edges = cv2.convertScaleAbs(cv2.Laplacian(gray, cv2.CV_16S))
            _, edges = cv2.threshold(edges, 13, 255, cv2.THRESH_BINARY)
            x, y, w, h = cv2.boundingRect(edges)
            if w and h:
                region = (max(0, x - 34), max(0, y - 28), min(dw, x + w + 34), min(dh, y + h + 28))
    x0, y0, x1, y1 = region
    scan = detector[y0:y1, x0:x1]
    if quick and max(scan.shape[:2]) > 896:
        scale = 896 / max(scan.shape[:2])
        scan = cv2.resize(scan, (round((x1 - x0) * scale), round((y1 - y0) * scale)), interpolation=cv2.INTER_AREA)
    fx, fy = width / dw, height / dh
    offset = numpy.array((x0 * fx, y0 * fy), dtype=numpy.float32)
    lines = flat_caption_lines(scan) if quick else []
    if lines:
        scan_h, scan_w = scan.shape[:2]
        ratio = numpy.array(((x1 - x0) * fx / scan_w, (y1 - y0) * fy / scan_h), dtype=numpy.float32)
        return [line * ratio + offset for line in lines]
    return [line + offset for line in translation.locate(scan, (x1-x0)*fx, (y1-y0)*fy)]


def flat_caption_lines(image, single_complete=False):
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    frequencies = numpy.bincount(gray[::4, ::4].ravel(), minlength=256)
    peak = int(frequencies.argmax())
    if peak > 112 or frequencies[max(0, peak - 4):peak + 5].sum() < gray[::4, ::4].size * .76:
        return []
    _, ink = cv2.threshold(gray, max(115, peak + 57), 255, cv2.THRESH_BINARY)
    linked = cv2.morphologyEx(ink, cv2.MORPH_CLOSE, numpy.ones((1, max(9, gray.shape[1] // 65)), numpy.uint8))
    _, _, components, _ = cv2.connectedComponentsWithStats(linked)
    height, width = gray.shape
    lines = []
    for left, top, w, h, _ in components[1:]:
        if w < 26 or not 7 <= h <= 54 or w < h * 2.8:
            continue
        density = cv2.countNonZero(ink[top:top+h, left:left+w]) / (w * h)
        if not .09 <= density <= .66:
            continue
        x0, y0, x1, y1 = max(0, left-3), max(0, top-3), min(width-1, left+w+3), min(height-1, top+h+3)
        lines.append(numpy.array(((x0, y0), (x1, y0), (x1, y1), (x0, y1)), dtype=numpy.float32))
    if single_complete:
        if len(lines) != 1:
            return []
        left, top = lines[0][0].astype(int)
        right, bottom = lines[0][2].astype(int)
        if cv2.countNonZero(ink[top:bottom+1, left:right+1]) < cv2.countNonZero(ink) * .995:
            return []
    return lines


def first_visible_lines(lines):
    if len(lines) <= 16:
        return lines
    geometry = []
    for line in lines:
        left, top = line.min(axis=0)
        right, bottom = line.max(axis=0)
        geometry.append((line, left, top, right, bottom))
    groups = []
    for row in sorted(geometry, key=lambda item: (item[2], item[1])):
        _, left, top, right, bottom = row
        height = max(4, bottom - top)
        for group in groups:
            _, before_left, before_top, _, before_bottom = group[-1]
            gap = top - before_bottom
            if (-height * .2 <= gap <= height * 2.7 and abs(left - before_left) <= max(14, height)
                    and .58 <= height / max(4, before_bottom - before_top) <= 1.72):
                group.append(row)
                break
        else:
            groups.append([row])
    groups.sort(key=lambda group: sum(row[3] - row[1] for row in group), reverse=True)
    selected = []
    for group in groups:
        if selected and len(selected) + len(group) > 16:
            continue
        selected.extend(row[0] for row in group)
        if len(selected) >= 16:
            break
    return selected


def preview_loop(state, stopping, shared):
    shown = 0
    sequence = 0
    while not stopping.wait(0.004):
        active = state["capture"]
        if isinstance(active, Capture) and not active.closed:
            active.check_capture()
        frame = active.frame if active is not None and not active.closed else None
        if frame is None or frame[0] == shown:
            continue
        shown, image = frame
        revision = active.settings[0]
        backend = "WGC"
        if isinstance(active, WindowFallback) or active.fallback is not None and frame is active.fallback.frame:
            backend = "GDI"
        h, w = image.shape[:2]
        scale = min(1, PREVIEW_WIDTH / w, PREVIEW_HEIGHT / h)
        if scale < 1:
            image = cv2.resize(image, (max(1, int(w * scale)), max(1, int(h * scale))),
                               interpolation=cv2.INTER_AREA)
        display = cv2.cvtColor(image, cv2.COLOR_BGR2BGRA)
        height, width = display.shape[:2]
        if active is not state["capture"] or active.closed or revision != active.settings[0]:
            continue
        sequence += 2
        slot = (sequence // 2) % 3
        offset = slot * SLOT_BYTES
        struct.pack_into("<q", shared, offset, sequence - 1)
        shared[offset + 8:offset + 8 + display.nbytes] = memoryview(display).cast("B")
        struct.pack_into("<q", shared, offset, sequence)
        source = active.fallback if isinstance(active, Capture) and backend == "GDI" else active
        send("frame", revision=revision, slot=slot, sequence=sequence, pixel_width=width,
             pixel_height=height, source_width=w, source_height=h,
             capture_fps=source.fps if source is not None else 0, capture_backend=backend)


class DisplayMessages:
    HOLD_SECONDS = .18
    CONFIRM_SECONDS = .10

    def __init__(self):
        self.visible = []
        self.cache = OrderedDict()
        self.job = None
        self.measurement_id = 0
        self.confirm_after_cut = False

    @staticmethod
    def identity(text):
        return re.sub(r"[\W_]+", "", text.casefold())

    @staticmethod
    def cache_key(message):
        return (message["model"], message["identity"], message["literals"],
                len(re.findall(r"\n\s*\n", message["raw"])), message.get("background", ""))

    @staticmethod
    def wait_budget(message):
        if message["model"] == "hymt2":
            return 25
        if "\n\n" in message["raw"] or len(message["raw"]) > 260:
            return 8
        return 4

    def background_for(self, message):
        box = message["box"]
        if not box.get("anchored") or box.get("paper") is None:
            return ""
        neighbors = []
        for previous in self.visible:
            if previous is message or previous["missing"] or previous["seen"] < 2 or len(previous["raw"].split()) < 6:
                continue
            other = previous["box"]
            if not other.get("anchored") or other.get("paper") is None or abs(other["x"] - box["x"]) > .04:
                continue
            gap = box["y"] - other["y"] - other["h"]
            common_width = min(box["x"] + box["w"], other["x"] + other["w"]) - max(box["x"], other["x"])
            colors = max(abs((box["paper"] >> shift & 255) - (other["paper"] >> shift & 255)) for shift in (0, 8, 16))
            if -.005 <= gap <= .12 and common_width >= min(box["w"], other["w"]) * .75 and colors <= 12:
                neighbors.append((gap, previous["raw"]))
        if not neighbors:
            return ""
        text = " ".join(min(neighbors, key=lambda pair: pair[0])[1].split())
        if len(text) > 420:
            return text[-421:].partition(" ")[2]
        return text

    @staticmethod
    def inside_box(part, panel):
        x = min(part["x"] + part["w"], panel["x"] + panel["w"] + .012) - max(part["x"], panel["x"] - .012)
        y = min(part["y"] + part["h"], panel["y"] + panel["h"] + .012) - max(part["y"], panel["y"] - .012)
        return x >= part["w"] * .67 and y >= part["h"] * .67

    @staticmethod
    def same_message(raw, identity, old):
        previous = old["identity"]
        if identity == previous:
            return tuple(sorted(literal_counts(raw).items())) == old["literals"]
        return (min(len(identity), len(previous)) >= max(32, max(len(identity), len(previous)) * .91)
                and SequenceMatcher(None, previous, identity, autojunk=False).ratio() >= .94
                and tuple(sorted(literal_counts(raw).items())) == old["literals"]
                and re.findall(r"\b(?:not|never|no|without)\b|n['’]t", raw.casefold()) ==
                    re.findall(r"\b(?:not|never|no|without)\b|n['’]t", old["raw"].casefold()))

    @staticmethod
    def is_fragment(raw, identity, old):
        previous = old["identity"]
        if not 24 <= len(identity) < len(previous) * .91:
            return False
        if not literal_values(raw) <= literal_values(old["raw"]):
            return False
        if identity in previous:
            return True
        match = SequenceMatcher(None, previous, identity, autojunk=False).find_longest_match()
        if match.size < len(identity) * .60:
            return False
        start = max(0, match.a - match.b)
        segment = previous[start:start + len(identity)]
        return SequenceMatcher(None, segment, identity, autojunk=False).ratio() >= .93

    def keep_complete_messages(self, boxes, frame=None):
        identities = [self.identity(box["raw"]) for box in boxes]
        fragments = set()
        restored = []
        for old in self.visible:
            panel = old["box"]
            if not old["text"] or (panel.get("source_lines", 1) < 2 and "\n\n" not in old["raw"]):
                continue
            nearby = [i for i, box in enumerate(boxes) if i not in fragments and self.inside_box(box, panel)]
            parts = {i for i in nearby if self.is_fragment(boxes[i]["raw"], identities[i], old)}
            if not parts:
                continue
            complete = any(self.same_message(boxes[i]["raw"], identities[i], old) for i in nearby if i not in parts)
            original = old.get("visual")
            current = self.visual_sample(frame, panel)
            if not complete and original is not None and current is not None and not self.same_text_pixels(original, current):
                continue
            replacement = any(len(identities[i]) >= max(30, len(old["identity"]) * .45)
                              for i in nearby if i not in parts)
            if complete or not replacement:
                fragments.update(parts)
                if not complete:
                    restored.append(panel)
        return sorted([box for i, box in enumerate(boxes) if i not in fragments] + restored,
                      key=lambda box: (box["y"], box["x"]))

    @staticmethod
    def visual_sample(frame, box):
        if frame is None:
            return None
        source = box.get("source") or box
        h, w = frame.shape[:2]
        x0, y0 = max(0, round(source["x"] * w)), max(0, round(source["y"] * h))
        x1 = min(w, round((source["x"] + source["w"]) * w))
        y1 = min(h, round((source["y"] + source["h"]) * h))
        if x1 - x0 < 4 or y1 - y0 < 3:
            return None
        patch = cv2.resize(frame[y0:y1, x0:x1], (128, 32), interpolation=cv2.INTER_AREA)
        return cv2.cvtColor(patch, cv2.COLOR_BGR2GRAY)

    @staticmethod
    def same_pixels(original, current):
        if original is None or current is None:
            return False
        delta = cv2.absdiff(original, current)
        return delta.mean() <= 1.2 and numpy.mean(delta > 15) <= .012

    @staticmethod
    def same_text_pixels(original, current):
        if original is None or current is None:
            return False
        if DisplayMessages.same_pixels(original, current):
            return True
        # Compare strong, signed stroke edges at the original text position.
        original_edges = cv2.Laplacian(original, cv2.CV_32F)
        strongest = numpy.abs(original_edges)
        mask = (strongest >= max(22, float(strongest.max()) * .40)).astype(numpy.uint8)
        if cv2.countNonZero(mask) < 24:
            return False
        bordered = cv2.copyMakeBorder(current, 1, 1, 1, 1, cv2.BORDER_REPLICATE)
        current_edges = cv2.Laplacian(bordered, cv2.CV_32F)
        scores = cv2.matchTemplate(current_edges, original_edges, cv2.TM_CCORR_NORMED, mask=mask)
        return bool(numpy.any(numpy.isfinite(scores) & (scores >= .80)))

    def discard_replaced(self, frame):
        if not self.visible or frame is None:
            return False
        kept = []
        for message in self.visible:
            original = message.get("visual")
            patch = self.visual_sample(frame, message["box"]) if original is not None else None
            if patch is not None and not self.same_pixels(original, patch):
                low, high, _, _ = cv2.minMaxLoc(patch)
                before_low, before_high, _, _ = cv2.minMaxLoc(original)
                if high - low <= 12 and before_high - before_low >= 32:
                    continue
            kept.append(message)
        removed = len(kept) != len(self.visible)
        if removed:
            self.confirm_after_cut = True
        self.visible = kept
        return removed

    @staticmethod
    def source_bounds(box):
        source = box.get("source") or box
        return (source["x"], source["y"], source["w"], source["h"])

    @classmethod
    def same_position(cls, a, b):
        a, b = a.get("source") or a, b.get("source") or b
        return cls.inside_box(a, b) or cls.inside_box(b, a)

    def observe(self, boxes, model, now, sampled=None, frame=None, minimum=0, timing=None):
        boxes = self.keep_complete_messages(boxes, frame)
        boxes = [box for box in boxes if text_length(box["raw"]) > minimum]
        unused = list(self.visible)
        visible = []
        confirm_new = frame is not None and (self.confirm_after_cut or any(message["text"] for message in unused))
        for box in boxes:
            raw = box["raw"]
            identity = self.identity(raw)
            literals = tuple(sorted(literal_counts(raw).items()))
            candidates = []
            for old in unused:
                previous = old["identity"]
                distance = abs(box["x"] - old["box"]["x"]) + abs(box["y"] - old["box"]["y"])
                if identity == previous and literals == old["literals"]:
                    candidates.append((0, distance, old))
                elif distance < .12 and self.same_message(raw, identity, old):
                    if old["text"] and old.get("visual") is not None and frame is not None:
                        current = self.visual_sample(frame, old["box"])
                        if not self.same_text_pixels(old["visual"], current):
                            continue
                    candidates.append((1, distance, old))
            if candidates:
                _, _, message = min(candidates, key=lambda item: item[:2])
                unused = [other for other in unused if other is not message]
                message["seen"] += 1
                if message["text"] is None and not message["requested"] and identity != message["identity"]:
                    message.update(identity=identity, raw=raw, literals=literals, seen=1, since=now,
                                   sampled=sampled if sampled is not None else now, timing=timing)
                old_box = message["box"]
                if (old_box.get("anchored") and not box.get("anchored") and
                    old_box["x"] <= box["x"] < old_box["x"] + old_box["w"] and
                    old_box["y"] <= box["y"] < old_box["y"] + old_box["h"]):
                    box = dict(old_box, raw=box["raw"])
            else:
                engine = model if len(raw.split()) >= 5 else "fast"
                if engine == "auto" and box.get("source_lines", 1) == 1 and len(raw) < 95 and "\n\n" not in raw:
                    engine = "fast"
                message = dict(identity=identity, literals=literals, raw=raw, model=engine, seen=1, since=now,
                               sampled=sampled if sampled is not None else now,
                               text=None, requested=False, ai_ms=0, confirm=confirm_new, timing=timing)
            if "visual" not in message or self.source_bounds(box) != self.source_bounds(message["box"]):
                signature = self.visual_sample(frame, box)
                if signature is not None:
                    message["visual"] = signature
            message.update(box=box, missing=False, expires=None)
            visible.append(message)
        for message in unused:
            if not message["text"] or text_length(message["raw"]) <= minimum:
                continue
            original = message.get("visual")
            current = self.visual_sample(frame, message["box"])
            competing = [other for other in visible if not other["missing"] and
                         self.same_position(other["box"], message["box"])]
            old_source = message["box"].get("source") or message["box"]
            more_complete = any(self.is_fragment(message["raw"], message["identity"], other)
                                and not self.inside_box(other["box"].get("source") or other["box"], old_source)
                                for other in competing)
            # An actual text replacement can stabilize across two OCR scans even
            # if most letters are shared (for example, a changed objective count).
            replacement = any(other["seen"] >= 2 and not self.same_message(other["raw"], other["identity"], message)
                              for other in competing)
            if self.same_pixels(original, current) and not more_complete:
                visible = [other for other in visible if not any(other is item for item in competing)]
                message["expires"] = None
            elif self.same_text_pixels(original, current) and not more_complete and not replacement:
                message["expires"] = None
            elif message.get("expires") is None:
                message["expires"] = now + self.HOLD_SECONDS
            message["missing"] = True
            visible.append(message)
        self.visible = visible

    def finalize(self, message, text, ai_ms=0, finished=None, cached=False):
        finished = finished if finished is not None else perf_counter()
        message["text"] = text
        if text:
            self.confirm_after_cut = False
        message["ai_ms"] = ai_ms
        message["elapsed"] = max(1, round((finished - message["sampled"]) * 1000))
        if text and message.get("timing"):
            self.measurement_id += 1
            capture, source, started, recognized, read_ms = message["timing"]
            message["measurement"] = dict(id=self.measurement_id, source=source, captured=capture,
                started=started + QPC_OFFSET, recognized=recognized + QPC_OFFSET,
                translating=message.get("translation_started", finished) + QPC_OFFSET,
                translated=finished + QPC_OFFSET, readback_ms=read_ms,
                engine="cache" if cached else "ai" if ai_ms else "fast")
        if text and (ai_ms > 0 or message["model"] == "fast"):
            key = self.cache_key(message)
            self.cache[key] = (text, ai_ms > 0)
            self.cache.move_to_end(key)
        while len(self.cache) > 384:
            self.cache.popitem(last=False)

    def pump(self, ai, translate, now, confirmation_delay=CONFIRM_SECONDS):
        changed = False
        for key, source, result, finished in ai.receive():
            if self.job is None or key is not self.job:
                continue
            self.job = None
            if any(key is message for message in self.visible) and key["text"] is None:
                if result and finished <= key["since"] + self.wait_budget(key):
                    self.finalize(key, result, max(1, round((finished - key["since"]) * 1000)), finished)
                else:
                    key["translation_started"] = perf_counter()
                    self.finalize(key, translate([source])[0])
                changed = True
        held_positions = [item["box"] for item in self.visible if item["missing"] and item["expires"] is None
                          and item["text"]]
        waiting = [message for message in self.visible if message["text"] is None
                   and (not message["confirm"] or message["seen"] >= 2 and now - message["since"] >= confirmation_delay)
                   and not any(self.same_position(message["box"], held) for held in held_positions)]
        for message in waiting:
            if message["requested"]:
                continue
            if message["model"] != "fast":
                if message["seen"] < 2 or now - message["since"] < confirmation_delay:
                    continue
                message["background"] = self.background_for(message)
            key = self.cache_key(message)
            cached = self.cache.get(key)
            if cached is not None:
                self.cache.move_to_end(key)
                self.finalize(message, cached[0], int(cached[1]), now, cached=True)
                changed = True
        waiting = [message for message in waiting if message["text"] is None]
        fast = [message for message in waiting if message["model"] == "fast" or ai.failed
                or now - message["since"] > self.wait_budget(message)]
        fast = fast[:12]
        fast_cache = getattr(getattr(translate, "__self__", None), "cache", ())
        cached_texts = {message["raw"] for message in fast if message["raw"] in fast_cache}
        for message in fast:
            message["translation_started"] = perf_counter()
        for message, text in zip(fast, translate([message["raw"] for message in fast]) if fast else []):
            self.finalize(message, text, cached=message["raw"] in cached_texts)
            changed = True
        if not ai.failed and self.job is None:
            candidate = next((message for message in waiting if message["text"] is None
                              and message["model"] != "fast"
                              and message["seen"] >= 2 and now - message["since"] >= confirmation_delay), None)
            if candidate is not None:
                candidate["requested"] = True
                candidate["translation_started"] = perf_counter()
                self.job = candidate
                ai.submit(candidate, [(candidate["raw"], candidate["background"])])
                changed = True
        current = [item for item in self.visible if not item["missing"] and item["text"] and item["seen"] >= 2]
        retained = [item for item in self.visible if not item["missing"] or item["expires"] is None or
                    (now < item["expires"] and not any(self.same_position(other["box"], item["box"]) for other in current))]
        if len(retained) != len(self.visible):
            self.visible = retained
            changed = True
        return changed

    def translating(self):
        return any(message is self.job and message["text"] is None for message in self.visible)

    def output(self):
        rows = []
        held = [item for item in self.visible if item["missing"]]
        for message in self.visible:
            if message["text"] and (message["missing"] or not any(
                    self.same_position(item["box"], message["box"]) for item in held)):
                box = {key: value for key, value in message["box"].items() if key != "raw"}
                rows.append(dict(box, text=message["text"], measurement=message.get("measurement")))
        return sorted(rows, key=lambda box: (box["y"], box["x"]))


def ocr_loop(state, stopping, translation, gpu):
    last_session = (None, None)
    last_frame = next_read = 0
    fingerprint = None
    previous_boxes = None
    previous_detector = None
    last_full_scan = 0
    last_fine_scan = 0
    fine_detector = None
    fine_fingerprint = None
    last_fine_check = 0
    source_started = 0
    needs_fine_scan = False
    scoped_scans = {}
    while not stopping.wait(.004):
        active = state["capture"]
        settings = active.settings if active else None
        session = (active, settings)
        if session != last_session:
            last_session, last_frame, next_read, fingerprint = session, 0, 0, None
            previous_boxes = None
            previous_detector = None
            fine_detector = None
            fine_fingerprint = None
            last_fine_check = 0
            last_full_scan = last_fine_scan = 0
            source_started = perf_counter()
            needs_fine_scan = False
            scoped_scans.clear()
        now = perf_counter()
        if active is None or active.closed or now < next_read:
            continue
        revision, level, minimum, fps, model, reading_regions = settings
        reading_region = reading_regions[0] if reading_regions else None
        gap = INTERVALS[level - 1]
        gpu_source = isinstance(active, GpuSource)
        if gpu_source:
            last_frame = now
        else:
            frame = active.frame
            if frame is None:
                continue
            if frame[0] == last_frame:
                if previous_boxes is not None:
                    state["scan"] = (active, settings, previous_boxes, last_frame, 0, frame[1], None)
                next_read = now + gap
                continue
            last_frame, image = frame
        next_read = now + gap
        started = now
        try:
            already_read = False
            if gpu_source:
                gpu.read_seconds = 0
                sample = gpu.read(active, settings, stopping, 1)
                if sample is None:
                    continue
            state["visual"] = (active, settings, sample[2] if gpu_source else image)
            if len(reading_regions) > 1:
                source = sample if gpu_source else (image.shape[1], image.shape[0], image)
                boxes, updated = scan_reading_regions(active, settings, stopping, translation,
                                                       gpu if gpu_source else None, source, scoped_scans, now)
                already_read = not updated
                signature = None
                if gpu_source:
                    detector = source[2]
            elif gpu_source:
                width, height, detector = sample
                limit = pixel_region(reading_region, detector.shape[1], detector.shape[0]) if reading_region else None
                if limit:
                    x0, y0, x1, y1 = limit
                    observed = detector[y0:y1, x0:x1]
                else:
                    observed = detector
                signature = (width, height, observed.shape, hash(observed.tobytes()))
                refine = False
                fine_due = (needs_fine_scan and now - last_full_scan >= .55 or now - last_fine_scan >= 2)
                if (signature != fine_fingerprint and now - source_started >= .55 and fine_due
                        and now - last_fine_check >= .20):
                    last_fine_check = now
                    refine = changed_region(fine_detector, observed, []) != (0, 0, 0, 0)
                if signature == fingerprint and not refine:
                    already_read = True
                else:
                    local_scan = (changed_region(previous_detector, detector, previous_boxes or [])
                                  if not refine and not limit else None)
                    if local_scan == (0, 0, 0, 0):
                        fingerprint = signature
                        state["scan"] = (active, settings, previous_boxes or [], last_frame, 0, detector, None)
                        continue
                    if now - last_full_scan >= 1.4:
                        local_scan = None
                    if local_scan is None:
                        last_full_scan = now
                        needs_fine_scan = not refine
                        lines = locate_screen(translation, detector, width, height, region=limit, quick=not refine)
                        if previous_boxes is None and not refine and not limit:
                            lines = first_visible_lines(lines)
                        boxes = []
                    else:
                        x0, y0, x1, y1 = local_scan
                        dh, dw = detector.shape[:2]
                        lines = locate_screen(translation, detector, width, height, region=local_scan)
                        touched = x0 / dw, y0 / dh, x1 / dw, y1 / dh
                        boxes = [box for box in (previous_boxes or []) if not overlaps(box, touched)]
                    if lines:
                        region = text_region(lines, width, height, reading_region)
                        native = gpu.read(active, settings, stopping, 2, region)
                        if native is None or native[:2] != (width, height):
                            continue
                        send("reading", revision=revision)
                        boxes.extend(translation.recognize(native[2], lines, width, height, *region[:2]))
                    boxes.sort(key=lambda box: (box["y"], box["x"]))
                    previous_detector = detector
                    if refine:
                        last_fine_scan = now
                        fine_detector = observed
                        fine_fingerprint = signature
            else:
                if reading_region:
                    x0, y0, x1, y1 = pixel_region(reading_region, image.shape[1], image.shape[0])
                    observed = image[y0:y1, x0:x1]
                else:
                    observed = image
                signature = (image.shape, hash(observed.tobytes()))
                if signature == fingerprint:
                    already_read = True
                else:
                    send("reading", revision=revision)
                    boxes = translation.read(image, 0, reading_region, quick=bool(reading_region and level >= 9))
            if active is not state["capture"] or active.closed or settings != active.settings:
                continue
            if already_read:
                if previous_boxes is not None:
                    state["scan"] = (active, settings, previous_boxes, last_frame, 0, detector if gpu_source else image, None)
                continue
            previous_boxes = boxes
            fingerprint = signature
            recognized = perf_counter()
            ocr_ms = max(1, round((recognized - started) * 1000))
            measured_from = gpu.capture_time if gpu_source else last_frame + QPC_OFFSET
            if 0 < measured_from <= recognized + QPC_OFFSET:
                source_name = "wgc" if gpu_source else "cpu"
            else:
                measured_from = started + QPC_OFFSET
                source_name = "scan"
            timing = (measured_from, source_name, started, recognized,
                      round(gpu.read_seconds * 1000, 1) if gpu_source else 0)
            state["scan"] = (active, settings, boxes, last_frame, ocr_ms, detector if gpu_source else image, timing)
        except Exception as exc:
            if active is state["capture"] and not active.closed and settings == active.settings:
                send("warning", revision=revision, message=str(exc))


def scan_reading_regions(active, settings, stopping, translation, gpu, source, scans, now):
    revision, level, _, _, _, regions = settings
    width, height, frame = source
    planned = []
    for region in regions:
        if stopping.is_set() or active.closed or settings != active.settings:
            break
        limit = pixel_region(region, frame.shape[1], frame.shape[0])
        x0, y0, x1, y1 = limit
        crop = frame[y0:y1, x0:x1]
        signature = width, height, crop.shape, hash(crop.tobytes())
        saved = scans.get(region)
        unchanged = saved is not None and signature == saved[0]
        refine_at = saved[2] if saved else now + .55
        refine = gpu is not None and saved is not None and now >= refine_at
        if unchanged and not refine:
            continue
        lines = locate_screen(translation, frame, width, height, region=limit, quick=not refine) if gpu else None
        native_region = text_region(lines, width, height, region) if lines else None
        planned.append((region, signature, refine, refine_at, lines, native_region))

    combined = None
    crops = [entry[-1] for entry in planned if entry[-1] is not None]
    union = shared_readback_box(crops)
    if union is not None:
        native = gpu.read(active, settings, stopping, 2, union)
        if native is not None and native[:2] == (width, height):
            combined = native[2]

    updated = False
    for region, signature, refine, refine_at, lines, native_region in planned:
        if stopping.is_set() or active.closed or settings != active.settings:
            break
        boxes = []
        if gpu is None:
            boxes = translation.read(frame, 0, region, quick=level >= 9)
        elif native_region is not None:
            x, y, w, h = native_region
            if combined is None:
                native = gpu.read(active, settings, stopping, 2, native_region)
                if native is None or native[:2] != (width, height):
                    continue
                pixels = native[2]
            else:
                dx, dy = x - union[0], y - union[1]
                pixels = combined[dy:dy+h, dx:dx+w]
            boxes = translation.recognize(pixels, lines, width, height, x, y)
        saved = scans.get(region)
        unchanged = saved is not None and signature == saved[0]
        if not unchanged or boxes != saved[1]:
            updated = True
        next_refine = (float("inf") if unchanged else now + 2) if refine else refine_at
        # A change after a precise pass schedules another precise pass for the new image.
        if not unchanged and not math.isfinite(next_refine):
            next_refine = now + .55
        scans[region] = signature, boxes, next_refine
    merged = []
    identities = {}
    for _, boxes, _ in scans.values():
        for box in boxes:
            identity = DisplayMessages.identity(box["raw"])
            matches = identities.setdefault(identity, [])
            if any(DisplayMessages.same_position(box, other) for other in matches):
                continue
            matches.append(box)
            merged.append(box)
    return sorted(merged, key=lambda box: (box["y"], box["x"])), updated


def shared_readback_box(crops):
    if len(crops) < 2:
        return None
    left = min(x for x, _, _, _ in crops)
    top = min(y for _, y, _, _ in crops)
    width = max(x + w for x, _, w, _ in crops) - left
    height = max(y + h for _, y, _, h in crops) - top
    # Keep distant regions separate rather than transferring a large area between them.
    if width * height > 1.10 * sum(w * h for _, _, w, h in crops):
        return None
    return left, top, width, height


def translation_loop(state, stopping, translation, ai):
    last_active = last_scan = last_region = None
    last_visual = None
    stats = dict(skipped=0, ocr_ms=0, translate_ms=0, total_ms=0)
    books = DisplayMessages()
    failure_sent = False
    while not stopping.wait(.004):
        active = state["capture"]
        settings = active.settings if active is not None else None
        region = settings[-1] if settings is not None else None
        if active is not last_active or region != last_region:
            last_active, last_region = active, region
            books.visible = []
            books.confirm_after_cut = False
            stats = dict(skipped=0, ocr_ms=0, translate_ms=0, total_ms=0)
        if active is None or active.closed:
            # Drain a running job even if the game was closed.
            books.pump(ai, translation.translate, perf_counter())
            continue
        revision, level, minimum, _, model, region = settings
        if model != "fast":
            ai.warmup.set()
        if ai.failed and not failure_sent and model != "fast":
            send("ai_unavailable", revision=revision)
            failure_sent = True

        incoming = state["scan"]
        updated = incoming is not None and incoming is not last_scan
        if updated:
            last_scan = incoming
            scan_owner, scan_settings, boxes, sampled, ocr_ms, frame, timing = incoming
            updated = scan_owner is active and scan_settings == settings
            if updated:
                eligible = [box for box in boxes if text_length(box["raw"]) > minimum]
                if ocr_ms or any(not message["missing"] and message["seen"] < 2 for message in books.visible):
                    books.observe(boxes, model, perf_counter(), sampled, frame, minimum, timing)
                if ocr_ms:
                    stats = dict(skipped=len(boxes) - len(eligible), ocr_ms=ocr_ms,
                                 translate_ms=0, total_ms=round((perf_counter() - sampled) * 1000))
                else:
                    updated = False
        started = perf_counter()
        visual = state.get("visual")
        if visual is not None and (visual is not last_visual or updated):
            last_visual = visual
            owner, visual_settings, frame = visual
            if owner is active and visual_settings == settings:
                updated = books.discard_replaced(frame) or updated
        # Keep the two-sample check, but avoid a separate 100 ms wait at high reading rates.
        delay = .035 if region and level >= 9 else books.CONFIRM_SECONDS
        finalized = books.pump(ai, translation.translate, started, delay)
        if finalized:
            stats["translate_ms"] = round((perf_counter() - started) * 1000)
        if (updated or finalized) and active is state["capture"] and not active.closed and settings == active.settings:
            publish_messages(revision, books, stats)


def publish_messages(revision, books, stats):
    ai_ms = max((item["ai_ms"] for item in books.visible), default=0)
    pending = int(books.translating())
    elapsed = max((item.get("elapsed", 0) for item in books.visible), default=0)
    send("translation", revision=revision, boxes=books.output(), ai_ms=ai_ms, pending=pending,
         **dict(stats, total_ms=elapsed or stats["total_ms"]))



def main():
    os.chdir(Path(__file__).absolute().parent)
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    cv2.setNumThreads(1)
    ai = LocalAi()
    if os.environ.get("GAME_TRANSLATE_MODEL") != "fast":
        ai.warmup.set()
    translation = Translation()
    sample = numpy.zeros((128, 704, 3), dtype=numpy.uint8)
    cv2.putText(sample, "Find the exit.", (16, 70), cv2.FONT_HERSHEY_SIMPLEX,
                1.5, (255, 255, 255), 3, cv2.LINE_AA)
    translation.read(sample, 0)
    translation.translate(["Find the exit."])
    shared = mmap.mmap(-1, SLOT_BYTES * 3, tagname=os.environ["GAME_TRANSLATE_PREVIEW"])
    tag = os.environ.get("GAME_TRANSLATE_OCR")
    gpu = GpuOcr(tag) if tag else None
    state = {"capture": None, "scan": None}
    stopping = threading.Event()
    threads = [
        threading.Thread(target=preview_loop, args=(state, stopping, shared), daemon=True),
        threading.Thread(target=ocr_loop, args=(state, stopping, translation, gpu), daemon=True),
        threading.Thread(target=translation_loop, args=(state, stopping, translation, ai), daemon=True),
    ]
    for thread in threads:
        thread.start()
    send("ready")
    try:
        for line in sys.stdin:
            if not line.strip():
                continue
            command = json.loads(line)
            active = state["capture"]
            minimum = int(command.get("skip_chars", 30))
            if minimum not in (10, 20, 30):
                minimum = 30
            level = min(10, max(1, int(command.get("capture_level", 7))))
            fps = 60 if command.get("capture_fps") == 60 else 30
            model = command.get("translation_model", "auto")
            if model not in ("auto", "fast", "hymt2"):
                model = "auto"
            regions = normalized_regions(command.get("regions", command.get("region")))
            settings = (command["revision"], level, minimum, fps, model, regions)
            if command.get("settings_only"):
                if active is not None and not active.closed:
                    active.settings = settings
                continue
            state["capture"] = None
            if active is not None:
                active.stop()
            if command["hwnd"]:
                if not user32.IsWindow(command["hwnd"]):
                    send("closed", revision=settings[0])
                    continue
                if gpu is not None and command.get("gpu_capture"):
                    state["capture"] = GpuSource(settings)
                    continue
                try:
                    state["capture"] = Capture(command["hwnd"], settings)
                except RuntimeError:
                    state["capture"] = WindowFallback(command["hwnd"], settings)
    finally:
        stopping.set()
        ai.close()
        active = state["capture"]
        if active is not None:
            active.stop()
        for thread in threads:
            thread.join(timeout=2)
        shared.close()
        if gpu is not None and not threads[1].is_alive():
            gpu.shared.close()


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        send("error", message=str(error))
        sys.exit(1)

