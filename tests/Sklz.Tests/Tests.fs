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

let private writeMultiConfig
    (cfgPath: string)
    (sources: (string * string) list)
    (claudeRoot: string)
    (codexRoot: string)
    (piRoot: string)
    (agyRoot: string)
    (strategy: string) =
    let lines =
        [ for name, path in sources do
              $"[sources.{name}]"
              $"path = \"{path}\""
              ""
          "[targets.claude]"
          $"path = \"{claudeRoot}\""
          ""
          "[targets.codex]"
          $"path = \"{codexRoot}\""
          ""
          "[targets.pi]"
          $"path = \"{piRoot}\""
          ""
          "[targets.agy]"
          $"path = \"{agyRoot}\""
          ""
          "[sync]"
          $"strategy = \"{strategy}\"" ]

    File.WriteAllText(cfgPath, String.concat "\n" lines + "\n")

[<Fact>]
let ``unsync decide covers every entry and ownership rule`` () =
    withTempDir (fun root ->
        let targetParent = Path.Combine(root, "targets", "claude")
        let targetPath = Path.Combine(targetParent, "pp")
        let superRoot = Path.Combine(root, "sources", "super")
        let dreamteamRoot = Path.Combine(root, "sources", "dreamteam")
        let superSkill = Path.Combine(superRoot, "pp")
        let otherSkill = Path.Combine(dreamteamRoot, "pp")
        let relativeToSuper = Path.GetRelativePath(targetParent, superSkill)
        let configuredRoots = [ superRoot; dreamteamRoot ]

        Assert.Equal(NotInstalled, decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [] Missing)

        Assert.Equal(
            Remove(RemovedKind.Link superSkill),
            decide
                targetParent
                targetPath
                configuredRoots
                configuredRoots
                [ superSkill + Path.DirectorySeparatorChar.ToString() ]
                true
                [ "dreamteam" ]
                (TargetEntry.Link superSkill)
        )

        Assert.Equal(
            Remove(RemovedKind.Link relativeToSuper),
            decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [ "dreamteam" ] (TargetEntry.Link relativeToSuper)
        )

        match decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [ "dreamteam" ] (TargetEntry.Link otherSkill) with
        | Skip(LinkedElsewhere resolved) -> Assert.Equal(resolveRealPath otherSkill, resolved)
        | other -> failwith $"Expected LinkedElsewhere skip, got {other}"

        match decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [] (RealDir true) with
        | Remove(RemovedKind.Copy _) -> ()
        | other -> failwith $"Expected Remove Copy, got {other}"

        Assert.Equal(Skip CopyNotOwnedBySelectedSource, decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] false [] (RealDir true))
        Assert.Equal(Skip(AmbiguousCopy [ "dreamteam" ]), decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [ "dreamteam" ] (RealDir true))
        Assert.Equal(Skip IsSourceDirectory, decide superRoot superSkill configuredRoots configuredRoots [ superSkill ] true [] (RealDir true))
        Assert.Equal(Skip NotASkillDir, decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [] (RealDir false))
        Assert.Equal(Skip NotADirectory, decide targetParent targetPath configuredRoots configuredRoots [ superSkill ] true [] TargetEntry.File))

[<Fact>]
let ``unsync removes owned copies, valid links, and broken links without touching sources`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "sources", "super")
        let otherRoot = Path.Combine(root, "sources", "other")
        let targetRoot = Path.Combine(root, "targets", "claude")
        Directory.CreateDirectory targetRoot |> ignore

        let copiedSrc = writeSkill sourceRoot "copied" "source-copy"
        let linkedSrc = writeSkill sourceRoot "linked" "source-link"
        let brokenSrc = Path.Combine(sourceRoot, "gone")
        let otherBrokenSrc = Path.Combine(otherRoot, "gone")

        syncSkill Copy copiedSrc targetRoot "copied" |> ignore
        syncSkill Symlink linkedSrc targetRoot "linked" |> ignore

        let brokenTarget = Path.Combine(targetRoot, "gone")
        Directory.CreateSymbolicLink(brokenTarget, brokenSrc) |> ignore

        let otherBrokenTarget = Path.Combine(targetRoot, "other-gone")
        Directory.CreateSymbolicLink(otherBrokenTarget, otherBrokenSrc) |> ignore

        let plainDir = Path.Combine(targetRoot, "not-a-skill")
        Directory.CreateDirectory plainDir |> ignore
        let plainFile = Path.Combine(targetRoot, "regular-file")
        File.WriteAllText(plainFile, "keep")

        let checkAndApply name srcPath =
            let target = Path.Combine(targetRoot, name)
            let decision = decide targetRoot target [ sourceRoot; otherRoot ] [ sourceRoot; otherRoot ] [ srcPath ] true [] (inspect target)

            match apply target decision with
            | Ok() -> decision
            | Error msg -> failwith msg

        match checkAndApply "copied" copiedSrc with
        | Remove(RemovedKind.Copy _) -> ()
        | other -> failwith $"Expected Remove Copy, got {other}"

        Assert.False(Directory.Exists(Path.Combine(targetRoot, "copied")))
        Assert.Equal("source-copy", File.ReadAllText(Path.Combine(copiedSrc, "SKILL.md")))

        match checkAndApply "linked" linkedSrc with
        | Remove(RemovedKind.Link _) -> ()
        | other -> failwith $"Expected Remove Link, got {other}"

        Assert.Equal(Missing, inspect (Path.Combine(targetRoot, "linked")))
        Assert.Equal("source-link", File.ReadAllText(Path.Combine(linkedSrc, "SKILL.md")))

        match checkAndApply "gone" brokenSrc with
        | Remove(RemovedKind.Link _) -> ()
        | other -> failwith $"Expected Remove Link, got {other}"

        Assert.Equal(Missing, inspect brokenTarget)

        match checkAndApply "other-gone" (Path.Combine(sourceRoot, "other-gone")) with
        | Skip(LinkedElsewhere _) -> ()
        | other -> failwith $"Expected LinkedElsewhere skip, got {other}"

        Assert.NotEqual(Missing, inspect otherBrokenTarget)

        Assert.Equal(Skip NotASkillDir, checkAndApply "not-a-skill" (Path.Combine(sourceRoot, "not-a-skill")))
        Assert.True(Directory.Exists plainDir)

        Assert.Equal(Skip NotADirectory, checkAndApply "regular-file" (Path.Combine(sourceRoot, "regular-file")))
        Assert.True(File.Exists plainFile))

[<Fact>]
let ``cli unsync by source removes only super-owned symlinks and preserves dreamteam overlaps`` () =
    withTempDir (fun root ->
        let superRoot = Path.Combine(root, "sources", "super")
        let dreamteamRoot = Path.Combine(root, "sources", "dreamteam")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let codexRoot = Path.Combine(root, "targets", "codex")
        let piRoot = Path.Combine(root, "targets", "pi")
        let agyRoot = Path.Combine(root, "targets", "agy")

        let superOnly = writeSkill superRoot "only-super" "---\nname: only-super\n---\n"
        let superShared = writeSkill superRoot "shared" "---\nname: shared\n---\nfrom super"
        let dreamShared = writeSkill dreamteamRoot "shared" "---\nname: shared\n---\nfrom dreamteam"
        let superCustom = writeSkill superRoot "folder-name" "---\nname: frontmatter-name\n---\n"

        syncSkill Symlink superOnly claudeRoot "only-super" |> ignore
        syncSkill Symlink superOnly agyRoot "only-super" |> ignore
        syncSkill Symlink superShared claudeRoot "shared" |> ignore
        syncSkill Symlink dreamShared codexRoot "shared" |> ignore
        syncSkill Symlink superCustom piRoot "frontmatter-name" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "super", superRoot; "dreamteam", dreamteamRoot ]
            claudeRoot
            codexRoot
            piRoot
            agyRoot
            "symlink"

        let dryCode, dryOut, dryErr =
            runCli cfgPath [| "unsync"; "--source"; "super"; "--from"; "all"; "--dry-run" |]

        Assert.Equal(0, dryCode)
        Assert.Equal("", dryErr)
        Assert.Contains("only-super ← claude (would remove)", dryOut)
        Assert.Contains("only-super ← agy (would remove)", dryOut)
        Assert.Contains("shared ← claude (would remove)", dryOut)
        Assert.Contains("shared ← codex (skipped: linked to", dryOut)
        Assert.Contains("frontmatter-name ← pi (would remove)", dryOut)
        Assert.Contains("Dry run: 4 would remove, 1 skipped, 7 not installed, 0 failed.", dryOut)
        Assert.True(isInstalled claudeRoot "only-super")
        Assert.True(isInstalled piRoot "frontmatter-name")

        let code, stdout, stderr =
            runCli cfgPath [| "unsync"; "--source"; "super"; "--from"; "all" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("only-super ← claude (removed)", stdout)
        Assert.Contains("only-super ← agy (removed)", stdout)
        Assert.Contains("shared ← claude (removed)", stdout)
        Assert.Contains("shared ← codex (skipped: linked to", stdout)
        Assert.Contains("frontmatter-name ← pi (removed)", stdout)
        Assert.Contains("Done: 4 removed, 1 skipped, 7 not installed, 0 failed.", stdout)

        Assert.False(isInstalled claudeRoot "only-super")
        Assert.False(isInstalled agyRoot "only-super")
        Assert.False(isInstalled claudeRoot "shared")
        Assert.True(isInstalled codexRoot "shared")
        Assert.False(isInstalled piRoot "frontmatter-name")
        Assert.True(File.Exists(Path.Combine(superOnly, "SKILL.md")))
        Assert.True(File.Exists(Path.Combine(superCustom, "SKILL.md"))))

[<Fact>]
let ``cli unsync copy strategy skips ambiguous copies under --source and removes once under --all`` () =
    withTempDir (fun root ->
        let superRoot = Path.Combine(root, "sources", "super")
        let dreamteamRoot = Path.Combine(root, "sources", "dreamteam")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let codexRoot = Path.Combine(root, "targets", "codex")
        let piRoot = Path.Combine(root, "targets", "pi")
        let agyRoot = Path.Combine(root, "targets", "agy")

        writeSkill superRoot "shared" "---\nname: shared\n---\n" |> ignore
        writeSkill dreamteamRoot "shared" "---\nname: shared\n---\n" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "super", superRoot; "dreamteam", dreamteamRoot ]
            claudeRoot
            codexRoot
            piRoot
            agyRoot
            "copy"

        let syncCode, _, _ = runCli cfgPath [| "sync"; "dreamteam/shared"; "--to"; "claude" |]
        Assert.Equal(0, syncCode)
        Assert.True(isInstalled claudeRoot "shared")

        let sourceCode, sourceOut, _ =
            runCli cfgPath [| "unsync"; "--source=super"; "--from=claude" |]

        Assert.Equal(0, sourceCode)
        Assert.Contains("shared ← claude (skipped: copy, also in dreamteam)", sourceOut)
        Assert.Contains("Done: 0 removed, 1 skipped, 0 not installed, 0 failed.", sourceOut)
        Assert.True(isInstalled claudeRoot "shared")

        let allCode, allOut, _ =
            runCli cfgPath [| "unsync"; "--all"; "--from"; "claude" |]

        Assert.Equal(0, allCode)
        let matchingLines =
            allOut.Split('\n')
            |> Array.filter (fun line -> line.Contains("shared ← claude"))

        Assert.Equal(1, matchingLines.Length)
        Assert.Contains("(removed)", matchingLines.[0])
        Assert.Contains("Done: 1 removed, 0 skipped, 0 not installed, 0 failed.", allOut)
        Assert.False(isInstalled claudeRoot "shared"))

[<Fact>]
let ``cli sync and unsync support --to/--from all, repeated flags, and validation errors`` () =
    withTempDir (fun root ->
        let superRoot = Path.Combine(root, "sources", "super")
        let dreamteamRoot = Path.Combine(root, "sources", "dreamteam")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let codexRoot = Path.Combine(root, "targets", "codex")
        let piRoot = Path.Combine(root, "targets", "pi")
        let agyRoot = Path.Combine(root, "targets", "agy")

        writeSkill superRoot "alpha" "---\nname: alpha\n---\n" |> ignore
        writeSkill superRoot "shared" "---\nname: shared\n---\n" |> ignore
        writeSkill dreamteamRoot "shared" "---\nname: shared\n---\n" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "super", superRoot; "dreamteam", dreamteamRoot ]
            claudeRoot
            codexRoot
            piRoot
            agyRoot
            "symlink"

        let syncAllCode, _, _ = runCli cfgPath [| "sync"; "alpha"; "--to"; "all" |]
        Assert.Equal(0, syncAllCode)
        Assert.True(isInstalled claudeRoot "alpha")
        Assert.True(isInstalled codexRoot "alpha")
        Assert.True(isInstalled piRoot "alpha")
        Assert.True(isInstalled agyRoot "alpha")

        let bareCode, _, bareErr = runCli cfgPath [| "unsync" |]
        Assert.Equal(1, bareCode)
        Assert.Contains("sklz unsync --source", bareErr)

        let conflictCode, _, conflictErr =
            runCli cfgPath [| "unsync"; "--source"; "super"; "--all"; "--from"; "claude" |]

        Assert.Equal(1, conflictCode)
        Assert.Contains("Specify only one of", conflictErr)

        let missingFromCode, _, missingFromErr =
            runCli cfgPath [| "unsync"; "alpha" |]

        Assert.Equal(1, missingFromCode)
        Assert.Contains("Missing --from", missingFromErr)

        let unknownSourceCode, _, unknownSourceErr =
            runCli cfgPath [| "unsync"; "--source"; "missing"; "--from"; "claude" |]

        Assert.Equal(1, unknownSourceCode)
        Assert.Contains("No source named 'missing'", unknownSourceErr)
        Assert.Contains("Known sources:", unknownSourceErr)
        Assert.Contains("super", unknownSourceErr)

        let ambiguousCode, _, ambiguousErr =
            runCli cfgPath [| "unsync"; "shared"; "--from"; "claude,codex" |]

        Assert.Equal(1, ambiguousCode)
        Assert.Contains("sklz unsync", ambiguousErr)
        Assert.Contains("--from claude,codex", ambiguousErr)

        // All validation errors must leave installed skills untouched.
        Assert.True(isInstalled claudeRoot "alpha")
        Assert.True(isInstalled codexRoot "alpha")

        // Repeated + comma-separated + duplicate targets work cleanly.
        let removeCode, removeOut, _ =
            runCli cfgPath [| "unsync"; "alpha"; "--from=claude,codex"; "--from"; "claude" |]

        Assert.Equal(0, removeCode)
        Assert.Contains("Done: 2 removed, 0 skipped, 0 not installed, 0 failed.", removeOut)
        Assert.False(isInstalled claudeRoot "alpha")
        Assert.False(isInstalled codexRoot "alpha")
        Assert.True(isInstalled piRoot "alpha")
        Assert.True(isInstalled agyRoot "alpha"))

[<Fact>]
let ``cli unsync rejects unsafe frontmatter skill names without touching siblings`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let siblingDir = Path.Combine(root, "targets", "escape")
        Directory.CreateDirectory siblingDir |> ignore
        File.WriteAllText(Path.Combine(siblingDir, "keep.txt"), "keep")

        writeSkill sourceRoot "evil" "---\nname: ../escape\n---\n" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", sourceRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let code, _, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

        Assert.Equal(1, code)
        Assert.Contains("Unsafe skill name", stderr)
        Assert.Equal("keep", File.ReadAllText(Path.Combine(siblingDir, "keep.txt"))))

[<Fact>]
let ``cli unsync exits non-zero when deletion fails`` () =
    if not (OperatingSystem.IsWindows()) then
        withTempDir (fun root ->
            let sourceRoot = Path.Combine(root, "sources", "work")
            let claudeRoot = Path.Combine(root, "targets", "claude")
            let src = writeSkill sourceRoot "locked" "---\nname: locked\n---\n"
            syncSkill Symlink src claudeRoot "locked" |> ignore

            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", sourceRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "symlink"

            let originalMode = File.GetUnixFileMode claudeRoot

            try
                File.SetUnixFileMode(
                    claudeRoot,
                    UnixFileMode.UserRead ||| UnixFileMode.UserExecute
                )

                let code, stdout, stderr =
                    runCli cfgPath [| "unsync"; "locked"; "--from"; "claude" |]

                Assert.Equal(1, code)
                Assert.Contains("locked ← claude (failed:", stderr)
                Assert.Contains("1 failed.", stdout)
            finally
                File.SetUnixFileMode(claudeRoot, originalMode))

[<Fact>]
let ``help output documents unsync in all three help entry points`` () =
    withTempDir (fun root ->
        let cfgPath = Path.Combine(root, "config.toml")

        for argv in
            [ [| "--help" |]
              [| "unsync"; "--help" |]
              [| "help"; "unsync" |] ] do
            let code, stdout, stderr = runCli cfgPath argv
            Assert.Equal(0, code)
            Assert.Equal("", stderr)
            Assert.Contains("sklz unsync", stdout)
            Assert.Contains("--source", stdout)
            Assert.Contains("--from", stdout)
            Assert.Contains("--dry-run", stdout)

        let _, unsyncHelpOut, _ = runCli cfgPath [| "unsync"; "--help" |]
        Assert.Contains("--source work,personal", unsyncHelpOut)
        Assert.Contains("--source work --source personal", unsyncHelpOut))

[<Fact>]
let ``cli unsync never deletes configured source directories including pi-as-source and aliases`` () =
    withTempDir (fun root ->
        let piRoot = Path.Combine(root, "pi-skills")
        let piAlias = Path.Combine(root, "pi-alias")
        let superRoot = Path.Combine(root, "super-skills")
        let claudeRoot = Path.Combine(root, "claude-skills")
        let codexRoot = Path.Combine(root, "codex-skills")
        let agyRoot = Path.Combine(root, "agy-skills")

        let piNative = writeSkill piRoot "native-pi" "---\nname: native-pi\n---\nkeep-me"
        let superSkill = writeSkill superRoot "from-super" "---\nname: from-super\n---\nfrom-super"
        Directory.CreateSymbolicLink(piAlias, piRoot) |> ignore

        // Sync super/from-super into pi (symlink) and pi/native-pi into claude (copy)
        syncSkill Symlink superSkill piRoot "from-super" |> ignore
        syncSkill Copy piNative claudeRoot "native-pi" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "pi", piRoot; "super", superRoot ]
            claudeRoot
            codexRoot
            piAlias
            agyRoot
            "copy"

        let piCode, piOut, _ = runCli cfgPath [| "unsync"; "--source"; "pi"; "--from"; "all" |]

        Assert.Equal(0, piCode)
        Assert.Contains("native-pi ← claude (removed)", piOut)
        Assert.Contains("native-pi ← pi (skipped: is a configured source directory)", piOut)
        Assert.Contains("from-super ← pi (skipped: is a configured source directory)", piOut)
        Assert.Contains("keep-me", File.ReadAllText(Path.Combine(piNative, "SKILL.md")))
        Assert.False(isInstalled claudeRoot "native-pi")
        Assert.True(isInstalled piRoot "from-super")

        let superCode, superOut, _ = runCli cfgPath [| "unsync"; "--source"; "super"; "--from"; "pi" |]

        Assert.Equal(0, superCode)
        Assert.Contains("from-super ← pi (removed)", superOut)
        Assert.False(isInstalled piRoot "from-super")
        Assert.Contains("from-super", File.ReadAllText(Path.Combine(superSkill, "SKILL.md")))
        Assert.Contains("keep-me", File.ReadAllText(Path.Combine(piNative, "SKILL.md"))))

[<Fact>]
let ``unsync resolves relative symlinks from the physical target directory when target root is symlinked`` () =
    withTempDir (fun root ->
        let selectedRoot = Path.Combine(root, "sources", "alpha")
        let unselectedRoot = Path.Combine(root, "nested", "sources", "alpha")
        let physicalTarget = Path.Combine(root, "nested", "target")
        let symlinkedTarget = Path.Combine(root, "target-link")

        writeSkill selectedRoot "skill" "---\nname: skill\n---\nselected" |> ignore
        let unselectedSkill = writeSkill unselectedRoot "skill" "---\nname: skill\n---\nunselected"
        Directory.CreateDirectory physicalTarget |> ignore
        Directory.CreateSymbolicLink(symlinkedTarget, physicalTarget) |> ignore

        // Relative link inside physicalTarget resolves to nested/sources/alpha/skill (unselected),
        // even though lexically from symlinkedTarget it would look like sources/alpha/skill (selected).
        let linkPath = Path.Combine(physicalTarget, "skill")
        Directory.CreateSymbolicLink(linkPath, Path.Combine("..", "sources", "alpha", "skill")) |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "selected", selectedRoot; "unselected", unselectedRoot ]
            symlinkedTarget
            (Path.Combine(root, "codex"))
            (Path.Combine(root, "pi"))
            (Path.Combine(root, "agy"))
            "symlink"

        let code, stdout, stderr =
            runCli cfgPath [| "unsync"; "--source"; "selected"; "--from"; "claude"; "--dry-run" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("skill ← claude (skipped: linked to", stdout)
        Assert.Contains(resolveRealPath unselectedSkill, stdout)
        Assert.Contains("Dry run: 0 would remove, 1 skipped, 0 not installed, 0 failed.", stdout))

[<Fact>]
let ``cli unsync cleans up stale dangling symlinks after source skill deletion`` () =
    withTempDir (fun root ->
        let superRoot = Path.Combine(root, "sources", "super")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let codexRoot = Path.Combine(root, "targets", "codex")
        let piRoot = Path.Combine(root, "targets", "pi")
        let agyRoot = Path.Combine(root, "targets", "agy")

        let staleByName = writeSkill superRoot "vanished-named" "---\nname: vanished-named\n---\n"
        let staleBySource = writeSkill superRoot "vanished-source" "---\nname: vanished-source\n---\n"

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig cfgPath [ "super", superRoot ] claudeRoot codexRoot piRoot agyRoot "symlink"

        let syncCode, _, _ = runCli cfgPath [| "sync"; "--all"; "--to"; "claude" |]
        Assert.Equal(0, syncCode)

        // Delete both skill source directories after syncing, leaving dangling links.
        Directory.Delete(staleByName, recursive = true)
        Directory.Delete(staleBySource, recursive = true)

        // Also place an external dangling link that must not be touched.
        let externalLink = Path.Combine(claudeRoot, "external-broken")
        Directory.CreateSymbolicLink(externalLink, Path.Combine(root, "outside", "missing")) |> ignore

        let namedCode, namedOut, _ =
            runCli cfgPath [| "unsync"; "vanished-named"; "--from"; "claude" |]

        Assert.Equal(0, namedCode)
        Assert.Contains("vanished-named ← claude (removed)", namedOut)
        Assert.Equal(Missing, inspect (Path.Combine(claudeRoot, "vanished-named")))

        let sourceCode, sourceOut, _ =
            runCli cfgPath [| "unsync"; "--source"; "super"; "--from"; "claude" |]

        Assert.Equal(0, sourceCode)
        Assert.Contains("vanished-source ← claude (removed)", sourceOut)
        Assert.Equal(Missing, inspect (Path.Combine(claudeRoot, "vanished-source")))
        Assert.NotEqual(Missing, inspect externalLink))

[<Fact>]
let ``cli unsync preserves source identity for aliased sources and shared target dry-run counts`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "sources", "shared-dir")
        let sharedTarget = Path.Combine(root, "targets", "shared")
        let sharedTargetAlias = Path.Combine(root, "targets", "shared-alias")
        let piRoot = Path.Combine(root, "targets", "pi")
        let agyRoot = Path.Combine(root, "targets", "agy")

        let src = writeSkill sourceRoot "alpha" "---\nname: alpha\n---\n"
        syncSkill Copy src sharedTarget "alpha" |> ignore
        Directory.CreateSymbolicLink(sharedTargetAlias, sharedTarget) |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "alias1", sourceRoot; "alias2", sourceRoot ]
            sharedTarget
            sharedTargetAlias
            piRoot
            agyRoot
            "copy"

        let dryCode, dryOut, _ =
            runCli cfgPath [| "unsync"; "--all"; "--from"; "claude,codex"; "--dry-run" |]

        Assert.Equal(0, dryCode)
        Assert.Contains("Dry run: 1 would remove, 0 skipped, 1 not installed, 0 failed.", dryOut)

        let liveCode, liveOut, _ =
            runCli cfgPath [| "unsync"; "--all"; "--from"; "claude,codex" |]

        Assert.Equal(0, liveCode)
        Assert.Contains("Done: 1 removed, 0 skipped, 1 not installed, 0 failed.", liveOut)
        Assert.False(isInstalled sharedTarget "alpha"))

[<Fact>]
let ``cli unsync distinguishes legacy [skills] and [sources.default] with different folders`` () =
    withTempDir (fun root ->
        let legacyRoot = Path.Combine(root, "sources", "legacy")
        let namedDefaultRoot = Path.Combine(root, "sources", "named-default")
        let claudeRoot = Path.Combine(root, "targets", "claude")

        let legacySkill = writeSkill legacyRoot "shared" "---\nname: shared\n---\nlegacy"
        writeSkill namedDefaultRoot "shared" "---\nname: shared\n---\nnamed" |> ignore
        syncSkill Copy legacySkill claudeRoot "shared" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        File.WriteAllText(
            cfgPath,
            $"[skills]\nsource = \"{legacyRoot}\"\n\n[sources.default]\npath = \"{namedDefaultRoot}\"\n\n[targets.claude]\npath = \"{claudeRoot}\"\n\n[sync]\nstrategy = \"copy\"\n"
        )

        let qualCode, _, qualErr = runCli cfgPath [| "unsync"; "default/shared"; "--from"; "claude" |]
        Assert.Equal(1, qualCode)
        Assert.Contains("ambiguous", qualErr)
        Assert.True(isInstalled claudeRoot "shared")

        let allCode, allOut, _ = runCli cfgPath [| "unsync"; "--all"; "--from"; "claude" |]
        Assert.Equal(0, allCode)
        Assert.Contains("Done: 1 removed, 0 skipped, 0 not installed, 0 failed.", allOut)
        Assert.False(isInstalled claudeRoot "shared"))

[<Fact>]
let ``apply refuses to delete replacement entries whose kind, link target, or identity changed`` () =
    withTempDir (fun root ->
        let targetRoot = Path.Combine(root, "targets", "claude")
        let realDir = writeSkill targetRoot "skill" "do-not-delete"

        match apply realDir (Remove(RemovedKind.Link "/tmp/expected")) with
        | Error msg ->
            Assert.Contains("no longer a symlink", msg)
            Assert.Equal("do-not-delete", File.ReadAllText(Path.Combine(realDir, "SKILL.md")))
        | Ok() -> failwith "Expected link-only apply to reject a real directory"

        let linkPath = Path.Combine(targetRoot, "replaced-link")
        let actualDest = writeSkill (Path.Combine(root, "sources", "other")) "other" "keep"
        Directory.CreateSymbolicLink(linkPath, actualDest) |> ignore

        match apply linkPath (Remove(RemovedKind.Link "/tmp/different-origin")) with
        | Error msg ->
            Assert.Contains("symlink destination changed", msg)
            Assert.NotEqual(Missing, inspect linkPath)
        | Ok() -> failwith "Expected apply to reject a symlink whose target changed"

        if not (OperatingSystem.IsWindows()) then
            let dirA = writeSkill targetRoot "copy-a" "a"
            let dirB = writeSkill targetRoot "copy-b" "b"
            let wrongId = tryFileIdentity dirB

            match apply dirA (Remove(RemovedKind.Copy wrongId)) with
            | Error msg ->
                Assert.Contains("replaced by another directory", msg)
                Assert.True(Directory.Exists dirA)
            | Ok() -> failwith "Expected apply to reject a directory whose identity changed")

[<Fact>]
let ``cli rejects empty values on individual --from, --to, and --source flag occurrences`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "sources", "super")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let src = writeSkill sourceRoot "alpha" "---\nname: alpha\n---\n"
        syncSkill Symlink src claudeRoot "alpha" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "super", sourceRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        for argv in
            [ [| "unsync"; "--source"; "super"; "--from="; "--from"; "claude" |]
              [| "unsync"; "--source="; "--source"; "super"; "--from"; "claude" |]
              [| "unsync"; "alpha"; "--from"; "claude," |]
              [| "sync"; "alpha"; "--to="; "--to"; "claude" |] ] do
            let code, _, stderr = runCli cfgPath argv
            Assert.Equal(1, code)
            Assert.Contains("Empty value", stderr)

        Assert.True(isInstalled claudeRoot "alpha"))

[<Fact>]
let ``unsync matches target entry casing using volume semantics`` () =
    withTempDir (fun root ->
        let probeDir = Path.Combine(root, "CaseProbe")
        Directory.CreateDirectory probeDir |> ignore
        let isCaseInsensitiveVolume = Directory.Exists(Path.Combine(root, "caseprobe"))

        if isCaseInsensitiveVolume then
            let sourceRoot = Path.Combine(root, "sources", "work")
            let claudeRoot = Path.Combine(root, "targets", "claude")
            writeSkill sourceRoot "alpha" "---\nname: alpha\n---\n" |> ignore
            writeSkill claudeRoot "Alpha" "---\nname: alpha\n---\n" |> ignore

            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", sourceRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "copy"

            let code, stdout, stderr = runCli cfgPath [| "unsync"; "alpha"; "--from"; "claude" |]

            Assert.Equal(0, code)
            Assert.Equal("", stderr)
            Assert.Contains("alpha ← claude (removed)", stdout)
            Assert.False(Directory.Exists(Path.Combine(claudeRoot, "Alpha"))))

[<Fact>]
let ``cli unsync protects source skills reached through directory symlinks`` () =
    withTempDir (fun root ->
        let sourceRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        Directory.CreateDirectory sourceRoot |> ignore
        let originalInTarget = writeSkill claudeRoot "linked-source" "---\nname: linked-source\n---\nkeep"
        Directory.CreateSymbolicLink(Path.Combine(sourceRoot, "linked-source"), originalInTarget) |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", sourceRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("linked-source ← claude (skipped: is a configured source directory)", stdout)
        Assert.Contains("keep", File.ReadAllText(Path.Combine(originalInTarget, "SKILL.md"))))

[<Fact>]
let ``cli unsync stale link discovery never authorizes deleting a copy in another target`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let codexRoot = Path.Combine(root, "targets", "codex")
        let src = writeSkill workRoot "foo" "---\nname: foo\n---\nwork"
        syncSkill Symlink src claudeRoot "foo" |> ignore
        let independentCopy = writeSkill codexRoot "foo" "---\nname: foo\n---\nindependent"
        Directory.Delete(src, recursive = true)

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            codexRoot
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude,codex" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("foo ← claude (removed)", stdout)
        Assert.Contains("foo ← codex (skipped: copy, no live skill in selected source)", stdout)
        Assert.Equal(Missing, inspect (Path.Combine(claudeRoot, "foo")))
        Assert.Contains("independent", File.ReadAllText(Path.Combine(independentCopy, "SKILL.md"))))

[<Fact>]
let ``cli unsync checks copy ownership using target volume case lookup`` () =
    withTempDir (fun root ->
        let probeDir = Path.Combine(root, "CaseProbe")
        Directory.CreateDirectory probeDir |> ignore
        let isCaseInsensitiveVolume = Directory.Exists(Path.Combine(root, "caseprobe"))

        if isCaseInsensitiveVolume then
            let workRoot = Path.Combine(root, "sources", "work")
            let personalRoot = Path.Combine(root, "sources", "personal")
            let claudeRoot = Path.Combine(root, "targets", "claude")

            writeSkill workRoot "alpha" "---\nname: alpha\n---\nwork" |> ignore
            writeSkill personalRoot "Alpha" "---\nname: Alpha\n---\npersonal" |> ignore
            let installedCopy = writeSkill claudeRoot "Alpha" "---\nname: Alpha\n---\npersonal"

            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", workRoot; "personal", personalRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "copy"

            let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

            Assert.Equal(0, code)
            Assert.Equal("", stderr)
            Assert.Contains("alpha ← claude (skipped: copy, also in personal)", stdout)
            Assert.Contains("personal", File.ReadAllText(Path.Combine(installedCopy, "SKILL.md"))))

[<Fact>]
let ``cli unsync protects source roots with equivalent Unicode NFC and NFD spellings`` () =
    withTempDir (fun root ->
        let nfcDir = Path.Combine(root, "caf\u00E9")
        let nfdDir = Path.Combine(root, "cafe\u0301")
        Directory.CreateDirectory nfcDir |> ignore
        let isNormalizationInsensitive = Directory.Exists nfdDir

        if isNormalizationInsensitive then
            let native = writeSkill nfcDir "espresso" "---\nname: espresso\n---\nkeep-unicode"
            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", nfcDir ]
                nfdDir
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "copy"

            let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

            Assert.Equal(0, code)
            Assert.Equal("", stderr)
            Assert.Contains("espresso ← claude (skipped: is a configured source directory)", stdout)
            Assert.Contains("keep-unicode", File.ReadAllText(Path.Combine(native, "SKILL.md"))))

[<Fact>]
let ``unsync resolves symlink components before collapsing parent hops`` () =
    withTempDir (fun root ->
        let deepParent = Path.Combine(root, "nested", "deep")
        let subDir = Path.Combine(deepParent, "sub")
        let workRoot = Path.Combine(deepParent, "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        Directory.CreateDirectory subDir |> ignore
        Directory.CreateDirectory claudeRoot |> ignore

        let selectedSkill = writeSkill workRoot "skill" "---\nname: skill\n---\nselected"
        Directory.CreateSymbolicLink(Path.Combine(claudeRoot, "jump"), subDir) |> ignore
        // On Unix, jump/../work/skill resolves jump -> nested/deep/sub, then .. -> nested/deep, then work/skill.
        let skillLink = Path.Combine(claudeRoot, "skill")
        Directory.CreateSymbolicLink(skillLink, Path.Combine("jump", "..", "work", "skill")) |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("skill ← claude (removed)", stdout)
        Assert.Equal(Missing, inspect skillLink)
        Assert.Contains("selected", File.ReadAllText(Path.Combine(selectedSkill, "SKILL.md"))))

[<Fact>]
let ``stripWindowsExtendedPrefix preserves extended UNC roots`` () =
    Assert.Equal(@"\\server\share\skills", stripWindowsExtendedPrefix @"\\?\UNC\server\share\skills")
    Assert.Equal(@"\\server\share\skills", stripWindowsExtendedPrefix @"\\?\unc\server\share\skills")
    Assert.Equal(@"C:\skills", stripWindowsExtendedPrefix @"\\?\C:\skills")

[<Fact>]
let ``cli unsync qualified name succeeds when live skill moved folders leaving a stale link`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")

        let oldDir = writeSkill workRoot "old-folder" "---\nname: foo\n---\n"
        syncSkill Symlink oldDir claudeRoot "foo" |> ignore
        Directory.Move(oldDir, Path.Combine(workRoot, "new-folder"))

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "work/foo"; "--from"; "claude" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("foo ← claude (removed)", stdout)
        Assert.Equal(Missing, inspect (Path.Combine(claudeRoot, "foo"))))

[<Fact>]
let ``cli unsync deduplicates case-alias target parents in dry-run and handles chained symlinks`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "Claude")
        let codexRoot = Path.Combine(root, "targets", "codex")
        let src = writeSkill workRoot "chained" "---\nname: chained\n---\n"

        syncSkill Symlink src claudeRoot "chained" |> ignore
        Directory.CreateDirectory codexRoot |> ignore
        // Chained symlink: codex/chained -> claude/chained -> work/chained
        Directory.CreateSymbolicLink(Path.Combine(codexRoot, "chained"), Path.Combine(claudeRoot, "chained")) |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            codexRoot
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let dryCode, dryOut, _ =
            runCli cfgPath [| "unsync"; "chained"; "--from"; "claude,codex"; "--dry-run" |]

        Assert.Equal(0, dryCode)
        Assert.Contains("Dry run: 2 would remove, 0 skipped, 0 not installed, 0 failed.", dryOut)

        let liveCode, liveOut, _ =
            runCli cfgPath [| "unsync"; "chained"; "--from"; "claude,codex" |]

        Assert.Equal(0, liveCode)
        Assert.Contains("Done: 2 removed, 0 skipped, 0 not installed, 0 failed.", liveOut)
        Assert.Equal(Missing, inspect (Path.Combine(claudeRoot, "chained")))
        Assert.Equal(Missing, inspect (Path.Combine(codexRoot, "chained")))

        // Case-alias parent deduplication on case-insensitive volumes
        let probeLower = Path.Combine(root, "targets", "claude")

        if Directory.Exists probeLower then
            syncSkill Symlink src claudeRoot "chained" |> ignore

            writeMultiConfig
                cfgPath
                [ "work", workRoot ]
                claudeRoot
                probeLower
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "symlink"

            let aliasDryCode, aliasDryOut, _ =
                runCli cfgPath [| "unsync"; "chained"; "--from"; "claude,codex"; "--dry-run" |]

            Assert.Equal(0, aliasDryCode)
            Assert.Contains("Dry run: 1 would remove, 0 skipped, 1 not installed, 0 failed.", aliasDryOut))

[<Fact>]
let ``cli unsync fails when an existing target directory cannot be enumerated`` () =
    if not (OperatingSystem.IsWindows()) then
        withTempDir (fun root ->
            let workRoot = Path.Combine(root, "sources", "work")
            let claudeRoot = Path.Combine(root, "targets", "claude")
            Directory.CreateDirectory workRoot |> ignore
            Directory.CreateDirectory claudeRoot |> ignore

            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", workRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "symlink"

            let originalMode = File.GetUnixFileMode claudeRoot

            try
                File.SetUnixFileMode(claudeRoot, UnixFileMode.None)

                let code, _, stderr =
                    runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

                Assert.Equal(1, code)
                Assert.Contains("Failed to inspect target 'claude'", stderr)
            finally
                File.SetUnixFileMode(claudeRoot, originalMode))

[<Fact>]
let ``cli unsync checks copy ownership per target slot rather than per batch`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let personalRoot = Path.Combine(root, "sources", "personal")
        let claudeRoot = Path.Combine(root, "targets", "claude")

        writeSkill workRoot "foo" "---\nname: foo\n---\nwork" |> ignore
        writeSkill personalRoot "foo" "---\nname: foo\n---\npersonal-foo" |> ignore
        let personalBar = writeSkill personalRoot "bar" "---\nname: bar\n---\npersonal-bar"

        let installedFoo = writeSkill claudeRoot "foo" "---\nname: foo\n---\npersonal-foo"
        syncSkill Copy personalBar claudeRoot "bar" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot; "personal", personalRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let code, stdout, stderr =
            runCli cfgPath [| "unsync"; "work/foo"; "personal/bar"; "--from"; "claude" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("foo ← claude (skipped: copy, also in personal)", stdout)
        Assert.Contains("bar ← claude (removed)", stdout)
        Assert.Contains("personal-foo", File.ReadAllText(Path.Combine(installedFoo, "SKILL.md")))
        Assert.False(isInstalled claudeRoot "bar"))

[<Fact>]
let ``cli unsync normalizes configured paths with symlink-parent hops consistently`` () =
    withTempDir (fun root ->
        let realSkills = Path.Combine(root, "skills")
        let deepDir = Path.Combine(root, "deep", "sub")
        Directory.CreateDirectory deepDir |> ignore
        let nativeSkill = writeSkill realSkills "native" "---\nname: native\n---\nkeep-native"
        let jumpLink = Path.Combine(root, "jump")
        Directory.CreateSymbolicLink(jumpLink, deepDir) |> ignore

        let configuredLexical = Path.Combine(jumpLink, "..", "skills")
        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", configuredLexical ]
            realSkills
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("native ← claude (skipped: is a configured source directory)", stdout)
        Assert.Contains("keep-native", File.ReadAllText(Path.Combine(nativeSkill, "SKILL.md"))))

[<Fact>]
let ``cli unsync preserves symlinks configured as source roots`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let workFoo = writeSkill workRoot "foo" "---\nname: foo\n---\nwork"
        syncSkill Symlink workFoo claudeRoot "foo" |> ignore
        let claudeFooLink = Path.Combine(claudeRoot, "foo")

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot; "rooted-link", claudeFooLink ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "work/foo"; "--from"; "claude" |]

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("foo ← claude (skipped: is a configured source directory)", stdout)
        Assert.NotEqual(Missing, inspect claudeFooLink))

[<Fact>]
let ``cli rejects duplicate live skill names within a single source`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        writeSkill workRoot "dir-a" "---\nname: dup\n---\na" |> ignore
        writeSkill workRoot "dir-b" "---\nname: dup\n---\nb" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let syncCode, _, syncErr = runCli cfgPath [| "sync"; "dup"; "--to"; "claude" |]
        Assert.Equal(1, syncCode)
        Assert.Contains("ambiguous", syncErr)
        Assert.False(isInstalled claudeRoot "dup")

        let unsyncCode, _, unsyncErr = runCli cfgPath [| "unsync"; "work/dup"; "--from"; "claude" |]
        Assert.Equal(1, unsyncCode)
        Assert.Contains("ambiguous", unsyncErr))

[<Fact>]
let ``cli unsync fails when an ancestor of a configured source or target is inaccessible`` () =
    if not (OperatingSystem.IsWindows()) then
        withTempDir (fun root ->
            let workRoot = Path.Combine(root, "sources", "work")
            let lockedParent = Path.Combine(root, "locked-parent")
            let personalRoot = Path.Combine(lockedParent, "personal")
            let claudeRoot = Path.Combine(root, "targets", "claude")

            writeSkill workRoot "foo" "---\nname: foo\n---\nwork" |> ignore
            writeSkill personalRoot "foo" "---\nname: foo\n---\npersonal" |> ignore
            let installedCopy = writeSkill claudeRoot "foo" "---\nname: foo\n---\npersonal"

            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", workRoot; "personal", personalRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "copy"

            let originalMode = File.GetUnixFileMode lockedParent

            try
                File.SetUnixFileMode(lockedParent, UnixFileMode.None)

                let srcCode, _, srcErr = runCli cfgPath [| "unsync"; "work/foo"; "--from"; "claude" |]
                Assert.Equal(1, srcCode)
                Assert.Contains("Failed to inspect source 'personal'", srcErr)
                Assert.Contains("personal", File.ReadAllText(Path.Combine(installedCopy, "SKILL.md")))

                // Also test inaccessible ancestor of target root
                writeMultiConfig
                    cfgPath
                    [ "work", workRoot ]
                    (Path.Combine(lockedParent, "claude"))
                    (Path.Combine(root, "targets", "codex"))
                    (Path.Combine(root, "targets", "pi"))
                    (Path.Combine(root, "targets", "agy"))
                    "copy"

                let tgtCode, _, tgtErr = runCli cfgPath [| "unsync"; "work/foo"; "--from"; "claude" |]
                Assert.Equal(1, tgtCode)
                Assert.Contains("Failed to inspect target 'claude'", tgtErr)
            finally
                File.SetUnixFileMode(lockedParent, originalMode))

[<Fact>]
let ``tryFileIdentity matches aliases and distinguishes separate directories on Unix`` () =
    if not (OperatingSystem.IsWindows()) then
        withTempDir (fun root ->
            let dirA = Path.Combine(root, "dir-a")
            let dirB = Path.Combine(root, "dir-b")
            let aliasA = Path.Combine(root, "alias-a")
            Directory.CreateDirectory dirA |> ignore
            Directory.CreateDirectory dirB |> ignore
            Directory.CreateSymbolicLink(aliasA, dirA) |> ignore

            let idA = tryFileIdentity dirA
            let idAliasA = tryFileIdentity aliasA
            let idB = tryFileIdentity dirB

            Assert.True(Option.isSome idA)
            Assert.Equal(idA, idAliasA)
            Assert.NotEqual(idA, idB))

[<Fact>]
let ``cli unsync dry-run plans 200 selected and 200 unselected skills quickly`` () =
    withTempDir (fun root ->
        let selectedRoot = Path.Combine(root, "sources", "selected")
        let unselectedRoot = Path.Combine(root, "sources", "unselected")
        let claudeRoot = Path.Combine(root, "targets", "claude")

        for i in 1 .. 200 do
            let s = writeSkill selectedRoot $"sel-{i}" $"---\nname: sel-{i}\n---\n"
            let u = writeSkill unselectedRoot $"unsel-{i}" $"---\nname: unsel-{i}\n---\n"
            syncSkill Symlink s claudeRoot $"sel-{i}" |> ignore
            syncSkill Symlink u claudeRoot $"unsel-{i}" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "selected", selectedRoot; "unselected", unselectedRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let sw = Diagnostics.Stopwatch.StartNew()
        let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "selected"; "--from"; "claude"; "--dry-run" |]
        sw.Stop()

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("Dry run: 200 would remove, 0 skipped, 0 not installed, 0 failed.", stdout)
        Assert.True(sw.ElapsedMilliseconds < 2000L, $"Expected fast planning, took {sw.ElapsedMilliseconds} ms"))

[<Fact>]
let ``cli unsync aborts when a source skill subdirectory or symlink destination is inaccessible`` () =
    if not (OperatingSystem.IsWindows()) then
        withTempDir (fun root ->
            let workRoot = Path.Combine(root, "sources", "work")
            let personalRoot = Path.Combine(root, "sources", "personal")
            let claudeRoot = Path.Combine(root, "targets", "claude")

            writeSkill workRoot "foo" "---\nname: foo\n---\nwork" |> ignore
            let lockedChild = writeSkill personalRoot "foo" "---\nname: foo\n---\npersonal"
            let installedCopy = writeSkill claudeRoot "foo" "---\nname: foo\n---\npersonal"

            let cfgPath = Path.Combine(root, "config.toml")

            writeMultiConfig
                cfgPath
                [ "work", workRoot; "personal", personalRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "copy"

            let origChildMode = File.GetUnixFileMode lockedChild

            try
                File.SetUnixFileMode(lockedChild, UnixFileMode.None)

                let code, _, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]
                Assert.Equal(1, code)
                Assert.Contains("Failed to inspect source 'personal' subdirectory", stderr)
                Assert.Contains("personal", File.ReadAllText(Path.Combine(installedCopy, "SKILL.md")))
            finally
                File.SetUnixFileMode(lockedChild, origChildMode)

            // Also verify inaccessible symlink destination below source root is not treated as deleted/stale
            let nestedParent = Path.Combine(workRoot, "nested")
            let nestedSkill = writeSkill nestedParent "deep-skill" "---\nname: deep-skill\n---\n"
            let deepLink = Path.Combine(claudeRoot, "deep-skill")
            Directory.CreateSymbolicLink(deepLink, nestedSkill) |> ignore

            writeMultiConfig
                cfgPath
                [ "work", workRoot ]
                claudeRoot
                (Path.Combine(root, "targets", "codex"))
                (Path.Combine(root, "targets", "pi"))
                (Path.Combine(root, "targets", "agy"))
                "symlink"

            let origNestedMode = File.GetUnixFileMode nestedParent

            try
                File.SetUnixFileMode(nestedParent, UnixFileMode.None)

                let code, _, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude" |]
                Assert.Equal(1, code)
                Assert.Contains("Failed to inspect", stderr)
                Assert.NotEqual(Missing, inspect deepLink)
            finally
                File.SetUnixFileMode(nestedParent, origNestedMode))

[<Fact>]
let ``cli unsync preserves symlinks required as ancestors of configured source roots`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let workFoo = writeSkill workRoot "foo" "---\nname: foo\n---\n"
        let nestedSkills = Path.Combine(workFoo, "skills")
        Directory.CreateDirectory nestedSkills |> ignore
        syncSkill Symlink workFoo claudeRoot "foo" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot; "dependent", Path.Combine(claudeRoot, "foo", "skills") ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "symlink"

        let code, stdout, stderr = runCli cfgPath [| "unsync"; "work/foo"; "--from"; "claude" |]
        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("foo ← claude (skipped: is a configured source directory)", stdout)
        Assert.NotEqual(Missing, inspect (Path.Combine(claudeRoot, "foo"))))

[<Fact>]
let ``cli unsync handles nested target roots consistently between dry-run and live execution`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        let codexRoot = Path.Combine(claudeRoot, "outer", "nested-codex")

        let outerSrc = writeSkill workRoot "outer" "---\nname: outer\n---\n"
        let innerSrc = writeSkill workRoot "inner" "---\nname: inner\n---\n"
        syncSkill Copy outerSrc claudeRoot "outer" |> ignore
        syncSkill Copy innerSrc codexRoot "inner" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            codexRoot
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let dryCode, dryOut, _ = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude,codex"; "--dry-run" |]
        Assert.Equal(0, dryCode)
        Assert.Contains("Dry run: 2 would remove, 0 skipped, 2 not installed, 0 failed.", dryOut)

        let liveCode, liveOut, liveErr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude,codex" |]
        Assert.Equal(0, liveCode)
        Assert.Equal("", liveErr)
        Assert.Contains("Done: 2 removed, 0 skipped, 2 not installed, 0 failed.", liveOut)
        Assert.False(Directory.Exists(Path.Combine(claudeRoot, "outer"))))

[<Fact>]
let ``cli unsync reports invalid targets alongside empty entries and actionable duplicate-default hint`` () =
    withTempDir (fun root ->
        let legacyRoot = Path.Combine(root, "sources", "legacy")
        let namedDefaultRoot = Path.Combine(root, "sources", "named")
        let claudeRoot = Path.Combine(root, "targets", "claude")
        writeSkill legacyRoot "shared" "---\nname: shared\n---\n" |> ignore
        writeSkill namedDefaultRoot "shared" "---\nname: shared\n---\n" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        File.WriteAllText(
            cfgPath,
            $"[skills]\nsource = \"{legacyRoot}\"\n\n[sources.default]\npath = \"{namedDefaultRoot}\"\n\n[targets.claude]\npath = \"{claudeRoot}\"\n"
        )

        let badCode, _, badErr = runCli cfgPath [| "unsync"; "shared"; "--from"; "bogus,,other" |]
        Assert.Equal(1, badCode)
        Assert.Contains("Unknown target: bogus", badErr)
        Assert.Contains("Empty value in --from", badErr)
        Assert.Contains("Unknown target: other", badErr)

        let dupCode, _, dupErr = runCli cfgPath [| "unsync"; "shared"; "--from"; "claude" |]
        Assert.Equal(1, dupCode)
        Assert.Contains("Rename the conflicting [sources.default]", dupErr)
        Assert.DoesNotContain("Re-run with the qualified form", dupErr))

[<Fact>]
let ``cli unsync dry-run plans 350 installed copies quickly`` () =
    withTempDir (fun root ->
        let workRoot = Path.Combine(root, "sources", "work")
        let claudeRoot = Path.Combine(root, "targets", "claude")

        for i in 1 .. 350 do
            let s = writeSkill workRoot $"copy-{i}" $"---\nname: copy-{i}\n---\n"
            syncSkill Copy s claudeRoot $"copy-{i}" |> ignore

        let cfgPath = Path.Combine(root, "config.toml")

        writeMultiConfig
            cfgPath
            [ "work", workRoot ]
            claudeRoot
            (Path.Combine(root, "targets", "codex"))
            (Path.Combine(root, "targets", "pi"))
            (Path.Combine(root, "targets", "agy"))
            "copy"

        let sw = Diagnostics.Stopwatch.StartNew()
        let code, stdout, stderr = runCli cfgPath [| "unsync"; "--source"; "work"; "--from"; "claude"; "--dry-run" |]
        sw.Stop()

        Assert.Equal(0, code)
        Assert.Equal("", stderr)
        Assert.Contains("Dry run: 350 would remove, 0 skipped, 0 not installed, 0 failed.", stdout)
        Assert.True(sw.ElapsedMilliseconds < 2000L, $"Expected fast copy planning, took {sw.ElapsedMilliseconds} ms"))
