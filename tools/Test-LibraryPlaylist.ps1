#requires -Version 7.0
# Favorites / 稍后再看 play queue and the sequential / shuffled list order.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$source = "using System;`nusing System.Collections.Generic;`nusing System.Globalization;`nusing System.Linq;`nusing BiliXbox.Models;`n"
foreach ($file in @('src/BiliXbox/Models/ApiModels.cs','src/BiliXbox/Models/AccountLibraryModels.cs','src/BiliXbox/Controls/MediaTimeFormatter.cs','src/BiliXbox/Controls/PlaybackEpisodeList.cs','src/BiliXbox/Controls/LibraryPlaylist.cs','tools/tests/LibraryPlaylist.Tests.cs')) {
    $source += [Environment]::NewLine + [regex]::Replace([IO.File]::ReadAllText((Join-Path $root $file)), '(?m)^using [^;]+;\r?\n', '')
}
Add-Type -TypeDefinition $source -CompilerOptions '/langversion:7.3'
[BiliXbox.Controls.LibraryPlaylistTests]::Run()
