/*
 * MacroCatalogTests.cs - macro-module availability and code projection
 */

/*

Copyright (c) 2026 Andrew Shkolik

All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using CNC.Core.Services;
using SenderNG.Modules.Plugins;
using Xunit;

namespace SenderNG.Tests;

public class MacroCatalogTests : IDisposable
{
    private readonly string _dir;
    private readonly SettingsService _settings;

    public MacroCatalogTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "senderng-macro-catalog-" + Guid.NewGuid().ToString("N"));
        _settings = new SettingsService(_dir);
    }

    [Fact]
    public void Catalog_exposes_runnable_macros_and_splits_their_code()
    {
        var macros = new MacroViewModel(_settings, new DemoGrblService(_settings.Load()));
        macros.Macros.Add(new MacroItem { Name = "Park", Code = "G0X1\n G0X2 \n\n" });
        macros.Macros.Add(new MacroItem { Name = "Empty", Code = "  " });
        var catalog = new MacroCatalog(macros, _settings);

        Assert.True(catalog.IsAvailable);
        var macro = Assert.Single(catalog.Macros);
        Assert.Equal("Park", macro.Name);
        Assert.Equal(["G0X1", "G0X2"], macro.Lines);
    }

    [Fact]
    public void Hiding_the_macro_module_makes_the_catalog_unavailable()
    {
        var macros = new MacroViewModel(_settings, new DemoGrblService(_settings.Load()));
        macros.Macros.Add(new MacroItem { Name = "Park", Code = "G0X1" });
        var catalog = new MacroCatalog(macros, _settings);

        var profile = _settings.Load();
        profile.Modules["macro"] = false;
        _settings.Save(profile);
        Assert.False(catalog.IsAvailable);

        profile.Modules["macro"] = true;
        _settings.Save(profile);
        Assert.True(catalog.IsAvailable);
    }

    [Fact]
    public void Catalog_without_macros_is_unavailable()
    {
        var macros = new MacroViewModel(_settings, new DemoGrblService(_settings.Load()));
        var catalog = new MacroCatalog(macros, _settings);

        Assert.False(catalog.IsAvailable);
        Assert.Empty(catalog.Macros);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
