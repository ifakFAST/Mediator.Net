Place config files in this directory (AppConfig.xml, ...).
If this directory contains no AppConfig.xml on container start, a default configuration
is copied into it (Dashboard listen-host = 0.0.0.0, Calc simba-location = /app/Simba/simba).

When you provide your own AppConfig.xml, it needs these settings for the container:
  Dashboard module (otherwise the Dashboard is not reachable from outside the container):
    <NamedValue name="listen-host" value="0.0.0.0"/>
  Calc module (for SIMBA calculations):
    <NamedValue name="simba-location" value="/app/Simba/simba"/>

Put SIMBA projects into a subfolder, e.g. ./Config/simba/, and reference them in the
calculation definition with the container path (e.g. /app/Config/simba/Process.simu),
so that the projects survive container rebuilds. The states of SIMBA calculations
are stored in ./Data (State_*.ssi).
