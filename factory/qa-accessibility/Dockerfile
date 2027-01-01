FROM debian:bookworm-slim
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    chromium chromium-driver python3-selenium python3-speechd orca at-spi2-core \
    speech-dispatcher speech-dispatcher-espeak-ng espeak-ng dbus-x11 xvfb xauth xdotool openbox \
    fonts-liberation ca-certificates libatk-adaptor gir1.2-atspi-2.0 pulseaudio-utils \
    && rm -rf /var/lib/apt/lists/*
RUN useradd --uid 11001 --no-create-home --home-dir /tmp/qa qa
USER 11001
ENV HOME=/tmp/qa XDG_RUNTIME_DIR=/tmp/qa/run LANG=C.UTF-8 LC_ALL=C.UTF-8 NO_AT_BRIDGE=0 GTK_MODULES=gail:atk-bridge
WORKDIR /tmp
COPY --chmod=0555 session.sh capture.py check.py /opt/probe/
ENTRYPOINT ["/opt/probe/session.sh"]
