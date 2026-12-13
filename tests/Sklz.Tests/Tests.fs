module Sklz.Tests

open System
open System.IO
open System.Text.RegularExpressions
open Xunit
open Spectre.Console
open Sklz.Config
open Sklz.Domain
open Sklz.Scanner
open Sklz.Sync
open Sklz.Table

let private withTempDir action =
    let path = Path.Combine(Path.GetTempPath(), "sklz-tests-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory path |> ignore

    try
        action path
    finally
        if Directory.Exists path then
            Directory.Delete(path, recursive = true)

let private writeSkill (root: string) (name: string) (contents: string) =
    let path = Path.Combine(root, name)
    Directory.CreateDirectory path |> ignore
    File.WriteAllText(Path.Combine(path, "SKILL.md"), contents)
    path

let private writeConfig (path: string) (strategy: string) =
    File.WriteAllText(path, $"[sync]\nstrategy = \"{strategy}\"\n")

let private withoutAnsi (text: string) =
    Regex.Replace(text, "\\u001B\\[[0-?]*[ -/]*[@-~]", "")

[<Fact>]
let ``list table fits narrow consoles and ellipsizes descriptions`` () =
    use output = new StringWriter()
    let settings = AnsiConsoleSettings()
    settings.Out <- AnsiConsoleOutput(output)
    settings.Ansi <- AnsiSupport.No

    let console = AnsiConsole.Create(settings)
    console.Profile.Width <- 60

    render console
        [ [ "very-long-skill-name-that-will-need-truncation"
            "This is an exceptionally long description which must be ellipsized rather than wrapped."
            "2026-08-02"
            "yes"
            "no"
            "yes"
            "no" ] ]

    let lines = output.ToString() |> withoutAnsi |> fun text -> text.TrimEnd().Split(Environment.NewLine)
    Assert.All(lines, fun line -> Assert.True(line.Length <= 60, $"Line exceeds the console width: {line}"))
    Assert.Contains("…", output.ToString())

[<Fact>]
let ``source rule escapes markup and abbreviates home paths`` () =
    let renderSourceAt width =
        use output = new StringWriter()
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(output)
        settings.Ansi <- AnsiSupport.No

        let console = AnsiConsole.Create(settings)
        console.Profile.Width <- width

        let path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "skills[personal]")
        renderSource console "source[personal]" path
        output.ToString()

    let expectedPath =
        "~" + Path.DirectorySeparatorChar.ToString() + "skills[personal]"

    let wideOutput = renderSourceAt 80 |> withoutAnsi
    Assert.Contains("source[personal]", wideOutput)
    Assert.Contains(expectedPath, wideOutput)

    let narrowOutput = renderSourceAt 60 |> withoutAnsi
    Assert.Contains("source[personal]", narrowOutput)
    Assert.DoesNotContain("skills[personal]", narrowOutput)

[<Fact>]
let ``list table uses accessible status glyphs with an ASCII fallback`` () =
    let renderStatuses unicode =
        use output = new StringWriter()
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(output)
        settings.Ansi <- AnsiSupport.No

        let console = AnsiConsole.Create(settings)
        console.Profile.Width <- 80
        console.Profile.Capabilities.Unicode <- unicode

        render console [ [ "skill"; "description"; "2026-08-02"; "yes"; "no"; "yes"; "no" ] ]
        output.ToString()

    let unicodeOutput = renderStatuses true
    Assert.Contains("✓", unicodeOutput)
    Assert.Contains("·", unicodeOutput)

    let asciiOutput = renderStatuses false
    Assert.Contains("+", asciiOutput)
    Assert.Contains("-", asciiOutput)

[<Theory>]
[<InlineData("copy")>]
[<InlineData("COPY")>]
[<InlineData("SyMlInK")>]
let ``sync strategies parse case-insensitively`` (value: string) =
    let expected = if value.Equals("copy", StringComparison.OrdinalIgnoreCase) then Copy else Symlink
    Assert.Equal(Some expected, SyncStrategy.tryParse value)

[<Fact>]
let ``default config path uses the sklz directory`` () =
    let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    let expected = Path.Combine(home, ".sklz", "config.toml")

    Assert.Equal(expected, defaultConfigPath)

[<Fact>]
let ``unknown sync strategy is rejected`` () =
    withTempDir (fun root ->
        let configPath = Path.Combine(root, "config.toml")
        writeConfig configPath "symlnik"

        match load configPath with
        | Error message ->
            Assert.Contains("symlnik", message)
            Assert.Contains("copy, symlink", message)
        | Ok _ -> failwith "Expected invalid strategy to be rejected")

[<Fact>]
let ``missing sync strategy defaults to copy`` () =
    withTempDir (fun root ->
        let configPath = Path.Combine(root, "config.toml")
        File.WriteAllText(configPath, "[targets.claude]\npath = \"/tmp/skills\"\n")

        match load configPath with
        | Ok config -> Assert.Equal(Copy, config.SyncStrategy)
        | Error message -> failwith message)

[<Fact>]
let ``copy sync creates an independent tree`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "source")
        let targetRoot = Path.Combine(root, "target")
        let source = writeSkill sourceRoot "skill" "original"
        Directory.CreateDirectory(Path.Combine(source, "nested")) |> ignore
        File.WriteAllText(Path.Combine(source, "nested", "data.txt"), "nested")

        let outcome = syncSkill Copy source targetRoot "skill"
        let target = Path.Combine(targetRoot, "skill")

        Assert.Equal(Created, outcome)
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "SKILL.md")))
        Assert.Equal("nested", File.ReadAllText(Path.Combine(target, "nested", "data.txt")))
        File.WriteAllText(Path.Combine(source, "SKILL.md"), "changed")
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "SKILL.md"))))

[<Fact>]
let ``symlink sync creates a live link recognized by list`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "source")
        let targetRoot = Path.Combine(root, "target")
        let source = writeSkill sourceRoot "skill" "original"

        // Sources may be configured relative to the working directory, while
        // directory links resolve relative targets from their destination.
        let relativeSource = Path.GetRelativePath(Directory.GetCurrentDirectory(), source)
        let outcome = syncSkill Symlink relativeSource targetRoot "skill"
        let target = Path.Combine(targetRoot, "skill")

        Assert.Equal(Created, outcome)
        Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
        Assert.True(isInstalled targetRoot "skill")
        File.WriteAllText(Path.Combine(source, "SKILL.md"), "changed")
        Assert.Equal("changed", File.ReadAllText(Path.Combine(target, "SKILL.md"))))

[<Fact>]
let ``sync overwrites a real directory without leftovers`` () =
    withTempDir (fun root ->
        let source = writeSkill (Path.Combine(root, "source")) "skill" "replacement"
        let targetRoot = Path.Combine(root, "target")
        let existing = writeSkill targetRoot "skill" "old"
        File.WriteAllText(Path.Combine(existing, "stale.txt"), "stale")

        let outcome = syncSkill Symlink source targetRoot "skill"
        let target = Path.Combine(targetRoot, "skill")

        Assert.Equal(Overwritten, outcome)
        Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
        Assert.False(File.Exists(Path.Combine(target, "stale.txt"))))

[<Fact>]
let ``sync replaces valid and broken symlinks without touching their targets`` () =
    withTempDir (fun root ->
        let source = writeSkill (Path.Combine(root, "source")) "skill" "replacement"
        let targetRoot = Path.Combine(root, "target")
        Directory.CreateDirectory targetRoot |> ignore
        let target = Path.Combine(targetRoot, "skill")
        let priorSource = writeSkill (Path.Combine(root, "prior-source")) "prior" "keep"
        Directory.CreateSymbolicLink(target, priorSource) |> ignore

        Assert.Equal(Overwritten, syncSkill Symlink source targetRoot "skill")
        Assert.Equal("keep", File.ReadAllText(Path.Combine(priorSource, "SKILL.md")))

        Directory.Delete target
        Directory.CreateSymbolicLink(target, Path.Combine(root, "missing")) |> ignore

        Assert.Equal(Overwritten, syncSkill Symlink source targetRoot "skill")
        Assert.True(isInstalled targetRoot "skill"))

[<Theory>]
[<InlineData("agy")>]
[<InlineData("AGY")>]
[<InlineData("Agy")>]
let ``agy target parses case-insensitively`` (value: string) =
    Assert.Equal(Some Agy, Target.tryParse value)
    Assert.Equal("agy", Target.name Agy)
    Assert.True(List.contains Agy Target.all)

[<Fact>]
let ``default config uses expected agy skills path`` () =
    let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    let expected = Path.Combine(home, ".gemini", "config", "skills")

    Assert.Equal(expected, defaultConfig.AgyPath)

[<Fact>]
let ``config loads custom agy target path and defaults when omitted`` () =
    withTempDir (fun root ->
        let customPath = Path.Combine(root, "agy-skills")
        let withAgy = Path.Combine(root, "with-agy.toml")
        File.WriteAllText(withAgy, $"[targets.agy]\npath = \"{customPath}\"\n")

        match load withAgy with
        | Ok config ->
            Assert.Equal(customPath, config.AgyPath)
            Assert.Equal(customPath, targetRoot config Agy)
        | Error message -> failwith message

        let withoutAgy = Path.Combine(root, "without-agy.toml")
        File.WriteAllText(withoutAgy, "[targets.claude]\npath = \"/tmp/skills\"\n")

        match load withoutAgy with
        | Ok config -> Assert.Equal(defaultConfig.AgyPath, config.AgyPath)
        | Error message -> failwith message)

[<Fact>]
let ``inventory and list model report agy install status`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "source")
        let claudeRoot = Path.Combine(root, "claude")
        let codexRoot = Path.Combine(root, "codex")
        let piRoot = Path.Combine(root, "pi")
        let agyRoot = Path.Combine(root, "agy")
        let skillSource = writeSkill sourceRoot "pp" "---\nname: pp\ndescription: Pyramid Principle\n---\n"

        syncSkill Copy skillSource agyRoot "pp" |> ignore

        let cfg: AppConfig =
            { Sources = [ { Name = "notes"; Path = sourceRoot } ]
              ClaudePath = claudeRoot
              CodexPath = codexRoot
              PiPath = piRoot
              AgyPath = agyRoot
              SyncStrategy = Copy }

        let inventories = Sklz.Inventory.build cfg
        let rows = Sklz.ListModel.ofInventories inventories
        let row = Assert.Single(rows)

        Assert.False(row.InstalledInClaude)
        Assert.False(row.InstalledInCodex)
        Assert.False(row.InstalledInPi)
        Assert.True(row.InstalledInAgy)
        Assert.Equal<string list>([ "pp"; "Pyramid Principle"; "—"; "no"; "no"; "no"; "yes" ], Sklz.ListModel.tableCells row)

        let json = Sklz.ListModel.toJson rows
        Assert.Contains("\"agy\": true", json))

[<Fact>]
let ``writeDefaultConfig includes agy target`` () =
    withTempDir (fun root ->
        let path = Path.Combine(root, "config.toml")
        let previous = Environment.GetEnvironmentVariable "SKLZ_CONFIG"

        try
            Environment.SetEnvironmentVariable("SKLZ_CONFIG", path)
            Assert.True(writeDefaultConfig ())
            let text = File.ReadAllText path
            Assert.Contains("[targets.agy]", text)
            Assert.Contains($"path = \"{defaultConfig.AgyPath}\"", text)
        finally
            Environment.SetEnvironmentVariable("SKLZ_CONFIG", previous))

let private runCli (configPath: string) (argv: string array) =
    let previousConfig = Environment.GetEnvironmentVariable "SKLZ_CONFIG"
    let previousOut = Console.Out
    let previousErr = Console.Error
    use stdout = new StringWriter()
    use stderr = new StringWriter()

    try
        Environment.SetEnvironmentVariable("SKLZ_CONFIG", configPath)
        Console.SetOut stdout
        Console.SetError stderr
        let code = Sklz.Program.main argv
        code, stdout.ToString(), stderr.ToString()
    finally
        Console.SetOut previousOut
        Console.SetError previousErr
        Environment.SetEnvironmentVariable("SKLZ_CONFIG", previousConfig)

[<Theory>]
[<InlineData("")>]
[<InlineData("   ")>]
[<InlineData(".")>]
[<InlineData("..")>]
[<InlineData("../escape")>]
[<InlineData("nested/skill")>]
[<InlineData("nested\\skill")>]
[<InlineData("/tmp/abs")>]
let ``tryTargetPath rejects unsafe skill names`` (unsafeName: string) =
    withTempDir (fun root ->
        let targetRoot = Path.Combine(root, "target")

        match tryTargetPath targetRoot unsafeName with
        | Error _ -> ()
        | Ok path -> failwith $"Expected '{unsafeName}' to be rejected, got {path}")

[<Fact>]
let ``sync rejects unsafe frontmatter skill names and leaves sibling directories untouched`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "source")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let siblingDir = Path.Combine(root, "targets", "escape")
        Directory.CreateDirectory siblingDir |> ignore
        File.WriteAllText(Path.Combine(siblingDir, "keep.txt"), "keep")

        writeSkill sourceRoot "evil" "---\nname: ../escape\n---\n" |> ignore
        writeSkill sourceRoot "good" "---\nname: good\n---\n" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")
        File.WriteAllText(
            cfgPath,
            $"[sources.work]\npath = \"{sourceRoot}\"\n\n[targets.claude]\npath = \"{claudeRoot}\"\n"
        )

        let code, _, stderr = runCli cfgPath [| "sync"; "--all"; "--to"; "claude" |]

        Assert.Equal(1, code)
        Assert.Contains("Unsafe skill name", stderr)
        Assert.Equal("keep", File.ReadAllText(Path.Combine(siblingDir, "keep.txt")))
        Assert.False(Directory.Exists(Path.Combine(claudeRoot, "good"))))
