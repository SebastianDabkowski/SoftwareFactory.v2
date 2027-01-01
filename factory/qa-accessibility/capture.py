"""Observe only text Orca successfully submitted to its speech service in this disposable desktop."""
import os
import runpy
import sys
import time
import json
import speechd

send = speechd.SSIPClient.speak

def record(client, text, *args, **kwargs):
    result = send(client, text, *args, **kwargs)
    with open(os.environ["HOME"] + "/speech.jsonl", "a", encoding="utf-8") as speech:
        speech.write(json.dumps([time.monotonic(), text]) + "\n")
    return result

speechd.SSIPClient.speak = record
sys.argv = ["/usr/bin/orca", "--replace", "--enable=speech", "--disable=braille"]
runpy.run_path("/usr/bin/orca", run_name="__main__")
