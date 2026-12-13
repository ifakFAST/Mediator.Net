Place config files in this directory (AppConfig.xml, ...).
If this directory contains no AppConfig.xml on container start, a default configuration
is copied into it (Dashboard listen-host = 0.0.0.0, Calc simba-location = /app/Simba/simba).

For SIMBA calculations, AppConfig.xml (Calc module) needs:
  <NamedValue name="simba-location" value="/app/Simba/simba"/>

Put SIMBA projects into a subfolder, e.g. ./Config/Simba/, and reference them in the
calculation definition with the container path (e.g. /app/Config/Simba/MyPlant/MyPlant.simu),
so that the projects and their state files survive container rebuilds.
