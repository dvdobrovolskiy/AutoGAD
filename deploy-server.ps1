# SPDX-License-Identifier: AGPL-3.0-or-later
# The family collector and both legacy intake routes are deployed together.
[CmdletBinding()]
param([string]$SshTarget = 'main-server', [switch]$Logs, [switch]$SetPassword,
      [string]$Query, [int]$QueryTimeout = 60)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '../GAD/deploy-server.ps1') @PSBoundParameters -Plugin 'autogad'
