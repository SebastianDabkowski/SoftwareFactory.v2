#!/bin/bash
set -euo pipefail
umask 077
if [[ $# == 0 ]]; then
    mkdir -p "$XDG_RUNTIME_DIR" "$HOME/site"
    tar -xf - -C "$HOME" --no-same-owner --no-same-permissions
    exec dbus-run-session -- xvfb-run -a -s '-screen 0 1440x1100x24 -nolisten tcp' "$0" desktop
fi
cd "$HOME"
export GSETTINGS_BACKEND=memory
openbox >window.log 2>&1 &
# Keep speech inside the container, silent and independent of the host's sound devices.
mkdir -p .config/speech-dispatcher
echo 'pcm.!default { type null }' >.asoundrc
cat >.config/speech-dispatcher/speechd.conf <<'EOF'
AddModule "espeak-ng" "sd_espeak-ng"
DefaultModule espeak-ng
AudioOutputMethod "alsa"
LogLevel 1
EOF
speech-dispatcher --spawn >service.log 2>&1
python3 /opt/probe/capture.py >reader.log 2>&1 &
export READER_PID=$!
sleep 2
exec python3 /opt/probe/check.py 2>driver.log
