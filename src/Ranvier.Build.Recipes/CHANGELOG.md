---
last_commit_released: c6b931368745c1780d8d290b1da409bc5e42be31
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

## 0.2.2 - 2026-12-03

### 🐞 Bug Fixes

* *(aot)* Remove double-hyphen XML comment in packaged Ranvier.Build.targets and test packed consumer ([c6b9313](https://github.com/ranvier-org/Ranvier.Build/commit/c6b931368745c1780d8d290b1da409bc5e42be31))

### 🔗 Dependencies

* `src/Ranvier.Build` updated to 0.2.2

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.Build/compare/b0b60c8055de8be1a8be8e508020e523693e800d..c6b931368745c1780d8d290b1da409bc5e42be31)</small></strong>

## 0.2.1 - 2026-12-03

### 🐞 Bug Fixes

* *(aot)* Upgrade Ranvier.Terminal to 0.1.4, ship buildTransitive --reflectionfree targets, and drop FSharp.Core NoWarn ([b0b60c8](https://github.com/ranvier-org/Ranvier.Build/commit/b0b60c8055de8be1a8be8e508020e523693e800d))

### 🔗 Dependencies

* `src/Ranvier.Build` updated to 0.2.1

<strong><small>[View changes on Github](https://github.com/ranvier-org/Ranvier.Build/compare/9284a4e26ec4f653c2fd68dee2550e80b7e03971..b0b60c8055de8be1a8be8e508020e523693e800d)</small></strong>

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
