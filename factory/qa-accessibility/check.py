"""Run a native browser zoom and Orca announcement check against a throwaway local build."""
import html
import json
import os
import re
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from mimetypes import guess_type
from pathlib import Path
from urllib.parse import unquote, urlsplit

from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.common.by import By
from selenium.webdriver.support.ui import WebDriverWait, Select
from selenium.webdriver.support import expected_conditions as EC
from selenium.webdriver.common.keys import Keys

site = Path("site").resolve()
case = json.loads(Path("case.json").read_text())
mount = case.get("mount", "/")
step = "startup"

def require(ok):
    if not ok:
        raise ValueError(step)

class Preview(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def serve(self):
        path = unquote(urlsplit(self.path).path)
        if not path.startswith(mount):
            return self.send_error(404)
        relative = path[len(mount):]
        key = self.command + " /" + relative
        mock = case.get("mock", {}).get(key)
        status = 200
        if mock is not None:
            data = json.dumps(mock.get("json")).encode()
            status = mock.get("status", 200)
            mime = "application/json"
        elif self.command == "GET" and not relative.startswith("api/"):
            file = (site / relative).resolve()
            if not file.is_relative_to(site):
                return self.send_error(404)
            if not file.is_file():
                file = site / "index.html"
            data, mime = file.read_bytes(), guess_type(file.name)[0] or "application/octet-stream"
        else:
            return self.send_error(404)
        self.send_response(status)
        self.send_header("Content-Type", mime + "; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = serve

def speak_text(text):
    return " ".join(re.findall(r"\w+", html.unescape(re.sub(r"<[^>]*>", "", text)).casefold()))

def announced(since, expected):
    if not Path("speech.jsonl").exists():
        return False
    heard = []
    for line in Path("speech.jsonl").read_text().splitlines():
        try:
            when, text = json.loads(line)
        except ValueError:
            continue
        if when >= since:
            heard.append(speak_text(text))
    return any(speak_text(expected) in item for item in heard) or speak_text(expected) in " ".join(heard)

def native_zoom(browser):
    def key(combo):
        subprocess.run(["xdotool", "key", "--clearmodifiers", combo], check=True, timeout=4)
        time.sleep(0.35)
    key("ctrl+0")
    ratio = lambda: browser.execute_script("return devicePixelRatio")
    before = ratio()
    width = browser.execute_script("return innerWidth")
    for _ in range(8):
        if ratio() >= before * 1.99:
            break
        key("ctrl+plus")
    require(abs(ratio() / before - 2) < 0.01)
    require(abs(browser.execute_script("return innerWidth") * 2 - width) <= 4)
    return before

def check(browser, base):
    global step
    step = "navigation"
    browser.set_page_load_timeout(12)
    start = case["start"].lstrip("/")
    browser.get(base + start)
    browser.execute_script("window.focus()")
    step = "native zoom"
    original = native_zoom(browser)
    wait = WebDriverWait(browser, 9)
    def element(selector):
        return wait.until(EC.visibility_of_element_located((By.CSS_SELECTOR, selector)))
    for n, action in enumerate(case["steps"]):
        step = "action " + str(n + 1)
        verb, selector, *args = action
        el = element(selector)
        if verb == "click":
            el.click()
        elif verb == "select":
            Select(el).select_by_value(args[0])
        elif verb == "fill":
            el.send_keys(Keys.CONTROL, "a")
            el.send_keys(args[0])
        elif verb != "wait":
            raise ValueError("invalid action")
    step = "visible validation"
    field = element(case["field"])
    target = element(case["focusLink"])
    expected = case["announcement"]
    require(len(speak_text(expected)) >= 8)
    require(speak_text(expected) in speak_text(target.text))
    require(speak_text(expected) in speak_text(browser.execute_script(
        "return Array.from((arguments[0].getAttribute('aria-describedby')||'').split(/\\s+/), "
        "id=>document.getElementById(id)?.textContent||'').join(' ')", field)))
    step = "reflow"
    require(browser.current_url.startswith(base))
    require(browser.execute_script("return document.documentElement.scrollWidth <= innerWidth+1"))
    require(abs(browser.execute_script("return devicePixelRatio") / original - 2) < 0.01)
    step = "summary focus"
    browser.execute_script("arguments[0].focus()", target)
    wait.until(lambda _: browser.switch_to.active_element == target)
    time.sleep(1.2)
    since = time.monotonic()
    target.send_keys(Keys.ENTER)
    wait.until(lambda _: browser.switch_to.active_element == field)
    step = "Orca speech on field focus"
    wait.until(lambda _: announced(since, expected))
    os.kill(int(os.environ["READER_PID"]), 0)
    require(browser.switch_to.active_element == field)
    print(json.dumps({"result":"PASS","zoomPercent":200,"viewport":browser.execute_script("return innerWidth"),
                      "overflow":False,"fieldFocus":True,"reader":"Orca","speechDispatcherMatched":True,
                      "offline":True,"browser":browser.capabilities["browserVersion"]}), flush=True)

if __name__ == "__main__":
    try:
        require(re.fullmatch(r"/(?:[A-Za-z0-9._-]+/)*", mount))
        server = ThreadingHTTPServer(("127.0.0.1", 0), Preview)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        opts = webdriver.ChromeOptions()
        for flag in ["--no-sandbox", "--force-renderer-accessibility", "--disable-background-networking",
                     "--no-first-run", "--disable-sync", "--disable-gpu", "--window-size=1360,980"]:
            opts.add_argument(flag)
        opts.binary_location = "/usr/bin/chromium"
        with webdriver.Chrome(service=Service("/usr/bin/chromedriver"), options=opts) as browser:
            check(browser, f"http://127.0.0.1:{server.server_port}" + mount)
    except Exception as exc:
        print(json.dumps({"result":"FAIL","step":step,"error":type(exc).__name__}), flush=True)
        raise SystemExit(1)
