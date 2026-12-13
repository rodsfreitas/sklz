module Sklz.Sync

open System
open System.IO
open Sklz.Config
open Sklz.Domain

type SyncOutcome =
    | Created
    | Overwritten

let targetRoot (cfg: AppConfig) =
    function
    | Claude -> cfg.ClaudePath
    | Codex -> cfg.CodexPath
    | Pi -> cfg.PiPath
    | Agy -> cfg.AgyPath

let rec private copyDirRecursive (src: string) (dst: string) =
    Directory.CreateDirectory dst |> ignore

    for f in Directory.GetFiles(src) do
        let dest = Path.Combine(dst, Path.GetFileName f)
        File.Copy(f, dest, overwrite = true)

    for d in Directory.GetDirectories(src) do
        let dest = Path.Combine(dst, Path.GetFileName d)
        copyDirRecursive d dest

// True iff something exists at [path] — including symlinks whose target is
// missing. We list the parent directory rather than relying on Directory/File
// .Exists, both of which follow symlinks and return false for broken ones.
let private entryExists (path: string) : bool =
    let parent = Path.GetDirectoryName path
    let name = Path.GetFileName path

    Directory.Exists parent
    && Directory.EnumerateFileSystemEntries(parent)
       |> Seq.exists (fun p -> Path.GetFileName p = name)

let private isRealDirectory (path: string) : bool =
    let di = DirectoryInfo path
    di.Exists && isNull di.LinkTarget

/// Remove whatever is at [path], without ever following a symlink. Real
/// directories are deleted recursively. Files and symlinks (broken or not,
/// to a file or to a directory) go through File.Delete, which uses unlink(2)
/// and only removes the entry itself.
let private removeEntry (path: string) =
    if isRealDirectory path then
        Directory.Delete(path, recursive = true)
    elif entryExists path then
        // File.Delete unlinks file links and works for directory links on
        // Unix. On Windows it rejects directory links, which Directory.Delete
        // removes without traversing their target.
        try
            File.Delete path
        with :? UnauthorizedAccessException ->
            Directory.Delete path

let private invalidFileNameChars = Path.GetInvalidFileNameChars() |> Set.ofArray

/// Resolve [targetParent]/[skillName] only when [skillName] is a single safe
/// folder name that stays directly inside [targetParent].
let tryTargetPath (targetParent: string) (skillName: string) : Result<string, string> =
    if String.IsNullOrWhiteSpace skillName then
        Error "Skill name cannot be empty."
    elif skillName = "." || skillName = ".." then
        Error $"Unsafe skill name '{skillName}': must be a single folder name."
    elif skillName.Contains '/' || skillName.Contains '\\' || Path.IsPathRooted skillName then
        Error $"Unsafe skill name '{skillName}': must not contain path separators or be rooted."
    elif skillName |> Seq.exists (fun c -> Set.contains c invalidFileNameChars) then
        Error $"Unsafe skill name '{skillName}': contains invalid filename characters."
    else
        let normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath targetParent)
        let candidate = Path.GetFullPath(Path.Combine(normalizedParent, skillName))
        let candidateParent = Path.GetDirectoryName candidate
        let candidateName = Path.GetFileName candidate

        if String.IsNullOrEmpty candidateParent
           || not (String.Equals(Path.TrimEndingDirectorySeparator candidateParent, normalizedParent, StringComparison.Ordinal))
           || not (String.Equals(candidateName, skillName, StringComparison.Ordinal)) then
            Error $"Unsafe skill name '{skillName}': resolves outside target directory."
        else
            Ok candidate

let private requireTargetPath (targetParent: string) (skillName: string) =
    match tryTargetPath targetParent skillName with
    | Ok path -> path
    | Error msg -> invalidArg (nameof skillName) msg

let private prepareTarget (targetParent: string) (skillName: string) =
    let target = requireTargetPath targetParent skillName
    let outcome = if entryExists target then Overwritten else Created

    removeEntry target
    Directory.CreateDirectory targetParent |> ignore
    target, outcome

/// Copy [sourceDir] into [targetParent]/[skillName]. If the destination
/// already exists in any form (real folder, file, or symlink) it is removed
/// first so the resulting copy is exact and no stale entries linger.
let copySkill (sourceDir: string) (targetParent: string) (skillName: string) : SyncOutcome =
    let target, outcome = prepareTarget targetParent skillName
    copyDirRecursive sourceDir target
    outcome

/// Link [targetParent]/[skillName] to [sourceDir]. Existing entries are
/// removed without following them, so replacing a link never touches its
/// target.
let symlinkSkill (sourceDir: string) (targetParent: string) (skillName: string) : SyncOutcome =
    let target, outcome = prepareTarget targetParent skillName
    Directory.CreateSymbolicLink(target, Path.GetFullPath sourceDir) |> ignore
    outcome

let syncSkill (strategy: SyncStrategy) (sourceDir: string) (targetParent: string) (skillName: string) =
    match strategy with
    | Copy -> copySkill sourceDir targetParent skillName
    | Symlink -> symlinkSkill sourceDir targetParent skillName

type TargetEntry =
    | Missing
    | Link of rawTarget: string
    | RealDir of hasSkillMd: bool
    | File

[<RequireQualifiedAccess>]
type RemovedKind =
    | Link
    | Copy

type SkipReason =
    | LinkedElsewhere of target: string
    | AmbiguousCopy of otherSources: string list
    | NotASkillDir
    | NotADirectory

type UnsyncDecision =
    | Remove of RemovedKind
    | NotInstalled
    | Skip of SkipReason

let private stripWindowsExtendedPrefix (path: string) =
    if path.StartsWith(@"\\?\", StringComparison.Ordinal) then
        path.Substring 4
    else
        path

let private normalizeFullPath (path: string) =
    Path.TrimEndingDirectorySeparator(Path.GetFullPath(stripWindowsExtendedPrefix path))

let private normalizeLinkTarget (targetParent: string) (rawTarget: string) =
    let cleaned = stripWindowsExtendedPrefix rawTarget

    let combined =
        if Path.IsPathRooted cleaned then cleaned
        else Path.Combine(targetParent, cleaned)

    Path.TrimEndingDirectorySeparator(Path.GetFullPath combined)

let private pathComparison =
    if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private pathsEqual (a: string) (b: string) =
    String.Equals(a, b, pathComparison)

/// Read-only inspection of [target], without following symlinks.
let inspect (target: string) : TargetEntry =
    if not (entryExists target) then
        Missing
    else
        let fileLink = FileInfo(target).LinkTarget
        let dirLink = DirectoryInfo(target).LinkTarget

        match fileLink, dirLink with
        | link, _ when not (isNull link) -> Link link
        | _, link when not (isNull link) -> Link link
        | _ ->
            if isRealDirectory target then
                RealDir(File.Exists(Path.Combine(target, "SKILL.md")))
            else
                File

/// Pure ownership & safety decision for unsyncing one (target, skillName) slot.
let decide
    (targetParent: string)
    (selectedSourcePaths: string list)
    (otherOwners: string list)
    (entry: TargetEntry)
    : UnsyncDecision =
    match entry with
    | Missing -> NotInstalled
    | Link rawTarget ->
        let resolvedLink = normalizeLinkTarget targetParent rawTarget
        let normalizedSelected = selectedSourcePaths |> List.map normalizeFullPath

        if normalizedSelected |> List.exists (pathsEqual resolvedLink) then
            Remove RemovedKind.Link
        else
            Skip(LinkedElsewhere resolvedLink)
    | RealDir true ->
        if List.isEmpty otherOwners then
            Remove RemovedKind.Copy
        else
            Skip(AmbiguousCopy otherOwners)
    | RealDir false -> Skip NotASkillDir
    | File -> Skip NotADirectory

/// Apply a previously computed unsync decision. Only removes when Remove.
let apply (targetPath: string) (decision: UnsyncDecision) : unit =
    match decision with
    | Remove _ -> removeEntry targetPath
    | NotInstalled
    | Skip _ -> ()
