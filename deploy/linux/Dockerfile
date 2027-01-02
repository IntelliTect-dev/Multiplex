# The Multiplex server for a Linux host (issue #97). scripts/Deploy-MultiplexLinux.ps1 publishes the
# server on the deploying PC into ./app, uploads this folder, and builds the image on the server, so
# the server needs only Docker. The deploy-image workflow builds the same image in GitHub Actions
# after every green ci run on main, and the host's auto-deploy runs it (#328). x64 only: Google Chrome is built for x64 only on Linux.
FROM mcr.microsoft.com/dotnet/aspnet:11.0

# Google Chrome for the sign-in browsers (the packaged Chrome; PuppeteerSharp's download is never
# used), and a virtual display for the browsers that run with a window (TripIt, LinkedIn, Delta, Delta SkyMiles,
# the Google Flights date views and every Google sign-in), because those sites refuse headless Chrome. ffmpeg is for installed
# providers: codi converts videos for Instagram with it.
# REFRESH changes once a day, so a rebuild picks up a new Chrome at most daily.
ARG REFRESH=unset
RUN echo "packages as of ${REFRESH}" \
 && apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl xvfb xauth ffmpeg fonts-liberation fonts-noto-color-emoji \
 && curl -fsSL -o /tmp/google-chrome.deb https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb \
 && apt-get install -y --no-install-recommends /tmp/google-chrome.deb \
 && rm -rf /tmp/google-chrome.deb /var/lib/apt/lists/*

# Loopback only: the Tailscale device shares this container's network and proxies to it. The data
# folder is absolute (an unset one would land under the working directory) and is a volume in
# compose.yaml, readable by the app user only. Installed providers (#186) are ~/multiplex/providers on
# the server, mounted read-only at /providers, so a new image keeps them.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://localhost:5190 \
    ASPNETCORE_HTTP_PORTS= \
    Multiplex__DataPath=/data \
    Multiplex__Providers__Path=/providers \
    Browser__ExecutablePath=/usr/bin/google-chrome-stable \
    DISPLAY=:99 \
    HOME=/home/app

# Xvfb runs as the app user and cannot make its socket folder itself the way it wants it (root's, 1777).
RUN mkdir -p /data /home/app /tmp/.X11-unix && chown app:app /data /home/app && chmod 700 /data /home/app \
 && chmod 1777 /tmp/.X11-unix
COPY app/ /app/
COPY entrypoint.sh /entrypoint.sh
COPY check-chrome.sh /check-chrome.sh
# The compose files and the auto-deploy job travel inside the image (#328): the host's auto-deploy
# takes them from an image whose provenance it has verified, never from an unsigned upload.
COPY compose.yaml serve.json chrome-seccomp.json auto-deploy.sh /deploy/
# The host's scheduled jobs (#396), which auto-deploy.sh installs from this verified image with their systemd timers.
COPY jobs/ /deploy/jobs/

USER app
WORKDIR /app
ENTRYPOINT ["/bin/sh", "/entrypoint.sh"]
