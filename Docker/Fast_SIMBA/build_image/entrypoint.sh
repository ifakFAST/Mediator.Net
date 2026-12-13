#!/bin/sh
# Container entrypoint for ifakFAST + SIMBA (runs under tini, see Dockerfile).
set -e

cd /app

# First start: if the mounted Config folder has no AppConfig.xml, seed it with the
# default configuration (and the matching example data) from /app/Defaults.
# Existing files are never overwritten.
if [ ! -f ./Config/AppConfig.xml ]; then
    echo "entrypoint: ./Config/AppConfig.xml not found - copying default configuration"
    mkdir -p ./Config ./Data
    cp -rn /app/Defaults/Config/. ./Config/
    cp -rn /app/Defaults/Data/. ./Data/
    # Give the copied files the owner of the mounted folder (on a bind mount: the host user),
    # so that the configuration can be edited on the host without root.
    chown -R "$(stat -c '%u:%g' ./Config)" ./Config
    chown -R "$(stat -c '%u:%g' ./Data)" ./Data
fi

if [ ! -f /app/Simba/license_simba7.xml ]; then
    echo "entrypoint: WARNING: no SIMBA license at /app/Simba/license_simba7.xml - SIMBA calculations will fail"
fi

# One virtual X server for all SIMBA instances.
# Stale lock/socket files are removed because /tmp survives a container restart,
# and Xvfb refuses to start if the lock file exists.
rm -f /tmp/.X99-lock /tmp/.X11-unix/X99
Xvfb :99 -screen 0 1024x768x24 -nolisten tcp &

# Wait for the X11 socket so that SIMBA never starts before Xvfb is ready.
for i in $(seq 1 50); do
    [ -e /tmp/.X11-unix/X99 ] && break
    sleep 0.1
done

# exec: MediatorCore receives the stop signal (SIGINT) forwarded by tini.
exec ./Bin/Mediator/MediatorCore --config=./Config/AppConfig.xml --title=ifakFAST --logdir=./Data --logname=LogFile "$@"
