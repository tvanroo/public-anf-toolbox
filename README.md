# Toby's Public ANF Scripts & Tools

# ⚠️ Warning

**Important Notice:**

This repository is published publicly as a resource for other Azure NetApp Files (ANF) and Azure specialists. However, please be aware of the following:

1. **Unofficial Content:** Nothing in this repository is official, supported, or thoroughly tested. This content is my own personal work and is not warranted in any way.
2. **No Endorsement:** While I work for NetApp, none of this content is officially from NetApp nor Microsoft, nor is it endorsed or supported by NetApp or Microsoft.
3. **Use at Your Own Risk:** Please use sound judgment, test anything you'll run, and ensure you fully understand any code or scripts you use from this repository.

By using any content from this repository, you acknowledge that you do so at your own risk and that you are solely responsible for any consequences that may arise.

## Script Safety Defaults

Most mutating scripts default to test or preview mode and require an explicit opt-in before changing Azure resources or source files. Review each script folder's README for the exact `$testMode`, `$previewOnly`, `$overwriteOutput`, `-DryRun`, or `-DeleteSourceAfterVerifiedCopy` behavior before running.

## ANF FSLogix Balancer

[![Download signed pilot EXE for Windows x64](ANF%20FSLogix%20Balancer/images/download-pilot.svg)](https://github.com/tvanroo/public-anf-toolbox/releases/download/anf-fslogix-balancer-v1.3.0-pilot/AnfBalancer.exe)

**Windows x64 · Pilot prerelease · For isolated testing only**

[Release notes](https://github.com/tvanroo/public-anf-toolbox/releases/tag/anf-fslogix-balancer-v1.3.0-pilot) · [SHA-256 checksum](https://github.com/tvanroo/public-anf-toolbox/releases/download/anf-fslogix-balancer-v1.3.0-pilot/AnfBalancer.exe.sha256) · [Tagged source](https://github.com/tvanroo/public-anf-toolbox/tree/anf-fslogix-balancer-v1.3.0-pilot/ANF%20FSLogix%20Balancer)

**[Administrator guide and support](ANF%20FSLogix%20Balancer/README.md)** · [Illustrated walkthrough](https://www.vanroojen.com/products/anf-fslogix-balancer.html) · [Report a pilot issue](https://github.com/tvanroo/public-anf-toolbox/issues/new?template=fslogix-balancer.yml)

The Windows pilot helps Azure Virtual Desktop administrators compare profile counts, capacity and throughput across Azure NetApp Files shares. Start in discovery mode, verify the search order on a test host, then review protected profile moves or scaling separately.

| I need to… | Start here |
| --- | --- |
| Check identity, networking and file permissions | [Architecture and permissions](ANF%20FSLogix%20Balancer/README.md#architecture-and-permissions) |
| Run a read-only pilot | [Installation and discovery](ANF%20FSLogix%20Balancer/README.md#install-and-check-discovery) |
| Understand priority and sensitivity | [Placement model](ANF%20FSLogix%20Balancer/README.md#how-placement-works) |
| Test Group Policy or Intune delivery | [Host verification](ANF%20FSLogix%20Balancer/README.md#verify-host-delivery) |
| Retire a profile location | [Migration procedure](ANF%20FSLogix%20Balancer/README.md#empty-a-share) |
| Investigate a failed check or interrupted copy | [Troubleshooting](ANF%20FSLogix%20Balancer/README.md#troubleshooting) |

# Index of Resources

- [Awesome Azure NetApp Files (ANF) - A curated list of Azure NetApp Files Resources](https://github.com/ANFTechTeam/awesome-anf)

- [Toby's ANF Scripts](#tobys-anf-scripts)

# Resource Contents

## Toby's ANF Scripts

### QoS Automation

The [unified ANF QoS runbook](ANF%20QoS/README.md) offers four manually selected allocation modes. Each entry below keeps its own Deploy to Azure button and preselects the corresponding mode. All modes support read-only shadow comparisons and optional classic or Flexible Service Level pool scaling. Pool scaling starts disabled.

- [Mimic Auto](https://github.com/tvanroo/public-anf-toolbox/blob/main/ANF%20QoS%20Mimic%20Auto)
    - Allocates _all_ pool throughput to volumes based on relative volume size. Result: Volume performance is governed by volume size.
- [Volume Equity](https://github.com/tvanroo/public-anf-toolbox/blob/main/ANF%20QoS%20Volume%20Equity)
    - Allocates _all_ pool throughput to volumes equally, regardless of volume size. Result: Volume performance is governed by volume quantity.
- [Performance](https://github.com/tvanroo/public-anf-toolbox/blob/main/ANF%20QoS%20Performance)
    - Allocates _all_ pool throughput to volumes based on historical average throughput usage. Result: Volume performance is governed by historical throughput usage.
- [Self Leveling](https://github.com/tvanroo/public-anf-toolbox/blob/main/ANF%20QoS%20Self%20Leveling)
    - Reallocates a defined percentage of throughput to volumes based on the historical frequency of throughput limit reached events. Result: Volume performance is adjusted to minimize throughput limit reached incidents.

### ANF Monitoring & Analytics

- [Throughput Metrics Collector](https://github.com/tvanroo/public-anf-toolbox/blob/main/ANF%20Throughput%20Metrics%20Collector)
    - Collects the last 30 days of throughput metrics for Azure NetApp Files volumes with 5-minute resolution and exports the data to CSV format. Result: Historical throughput data for analysis and reporting.

### ANF Build Automation

- [Automated ANF Build & Teardown](https://github.com/tvanroo/public-anf-toolbox/blob/main/Automated%20Build%20and%20Teardown)
    - Quick build/teardown of ANF Account, Capacity Pool, and Volume(s). Variables can be edited to match deployment requirements.

### ANF Scaling Plan
- [ANF Weekend Scaling Plan (Move volumes between Service Levels)](https://github.com/tvanroo/public-anf-toolbox/tree/main/ANF%20Weekend%20Scaling%20Plan)
    - Moves volumes to a lower Service Level on the weekend and back to the higher Service Level for the work week to reduce active data costs for ~35% of the week.
    - Note: Moving a volume back down to a lower Service Level (e.g. from Premium to Standard) requires 24 hours on the higher Service Level. Therefore, this cost saving strategy works for weekends but is not able to reach daily after-hours granularity.
- [ANF Daily Pool Size Scaling Plan (Increase size & throughput of Pool & Volume)](https://github.com/tvanroo/public-anf-toolbox/tree/main/ANF%20Daily%20Pool%20Size%20Scaling%20Plan)
    - Resizes the Capacity Pool and allocates throughput to volumes equally to scale up/down performance for on/off hours.
    - Note: Unlike switching Service Levels, increasing and decreasing the size of the pool and then throughput allocation can happen anytime. This cost saving strategy can capture after-hours and weekend savings.

### Migration Tools
- [ANF Move AVD Profiles](https://github.com/tvanroo/public-anf-toolbox/tree/main/ANF%20Move%20AVD%20Profiles)
    - Migrates FSLogix AVD (Azure Virtual Desktop) profiles from existing SMB shares to Azure NetApp Files SMB shares with intelligent conflict resolution and profile-in-use detection for safe cutover operations.
- [Robocopy Booster](https://github.com/tvanroo/public-anf-toolbox/tree/main/Robocopy%20Booster)
    - Runs multiple source-to-destination Robocopy commands in parallel to speed up many-small-file migrations. Includes dry-run support, non-overlapping path guards, conservative concurrency defaults, durable per-job logs, and delta rerun behavior in one canonical script.
