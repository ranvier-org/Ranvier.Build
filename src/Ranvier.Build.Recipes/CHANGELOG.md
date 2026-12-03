---
last_commit_released: 9284a4e26ec4f653c2fd68dee2550e80b7e03971
include:
  - ../Ranvier.Build/
  - ../Ranvier.Build.Tui/
  - ../../Directory.Build.props
depends_on:
  - ../Ranvier.Build/
updaters:
  - xml:
      file: Ranvier.Build.Recipes.fsproj
      selector: /Project/PropertyGroup/Version
---

# Changelog

This changelog is generated from conventional commits by
[EasyBuild.ShipIt](https://github.com/easybuild-org/EasyBuild.ShipIt).

## 0.2.0 - 2026-12-03

### 🚀 Features

* *(tui)* Add Ranvier.Build.Tui interactive terminal UI and AI execution bridge ([9284a4e](https://github.com/ranvier-org/Ranvier.Build/commit/9284a4e26ec4f653c2fd68dee2550e80b7e03971))

### 🔗 Dependencies

* `src/Ranvier.Build` updated to 0.2.0

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.Build/compare/1a618c76e0595dd7e1008e36df3a054d8981b86c..9284a4e26ec4f653c2fd68dee2550e80b7e03971)</small></strong>

## 0.1.0 - 2026-12-02

### 🚀 Features

* Initialise Ranvier.Build ([1e5a94b](https://github.com/ranvier-org/Ranvier.Build/commit/1e5a94b59363e2c7f51153a9d11f3643d2c90467))

### 🔗 Dependencies

* `src/Ranvier.Build` updated to 0.1.0
