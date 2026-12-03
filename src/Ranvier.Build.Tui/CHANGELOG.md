---
force_version: 0.2.0
include:
  - ../Ranvier.Build/
  - ../Ranvier.Build.Recipes/
  - ../../Directory.Build.props
depends_on:
  - ../Ranvier.Build/
updaters:
  - xml:
      file: Ranvier.Build.Tui.fsproj
      selector: /Project/PropertyGroup/Version
---

# Changelog

This changelog is generated from conventional commits by
[EasyBuild.ShipIt](https://github.com/easybuild-org/EasyBuild.ShipIt).
