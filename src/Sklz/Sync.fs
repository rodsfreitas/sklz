module Sklz.Sync

open System
open System.IO
open System.Runtime.InteropServices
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
    | CopyNotOwnedBySelectedSource
    | IsSourceDirectory
    | NotASkillDir
    | NotADirectory

type UnsyncDecision =
    | Remove of RemovedKind
    | NotInstalled
    | Skip of SkipReason

type StaleLink =
    { SkillName: string
      ResolvedTarget: string }

module private NativeUnix =
    [<DllImport("libc", EntryPoint = "realpath", SetLastError = true)>]
    extern IntPtr private realpath(string path, IntPtr resolvedPath)

    [<DllImport("libc", EntryPoint = "free")>]
    extern void private free(IntPtr ptr)

    let tryRealPath (path: string) : string option =
        let ptr = realpath (path, IntPtr.Zero)

        if ptr = IntPtr.Zero then
            None
        else
            try
                match Marshal.PtrToStringUTF8 ptr with
                | null -> None
                | resolved -> Some(Path.TrimEndingDirectorySeparator resolved)
            finally
                free ptr

let stripWindowsExtendedPrefix (path: string) =
    if path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) then
        @"\\" + path.Substring 8
    elif path.StartsWith(@"\\?\", StringComparison.Ordinal) then
        path.Substring 4
    else
        path

let private tryGetLinkTarget (path: string) : string option =
    match FileInfo(path).LinkTarget with
    | link when not (isNull link) -> Some link
    | _ ->
        match DirectoryInfo(path).LinkTarget with
        | link when not (isNull link) -> Some link
        | _ -> None

let private volumeSeesEntry (candidate: string) : bool =
    Directory.Exists candidate
    || File.Exists candidate
    || Option.isSome (tryGetLinkTarget candidate)

/// Resolve [skillName] inside [targetParent] using the volume's own lookup
/// semantics (O(1) syscall first) and returning the on-disk entry path so
/// case-insensitive and normalization-insensitive volumes match entries whose
/// spelling differs.
let resolveExistingEntry (targetParent: string) (skillName: string) : string option =
    if not (Directory.Exists targetParent) then
        None
    else
        let candidate = Path.Combine(targetParent, skillName)

        if not (volumeSeesEntry candidate) then
            None
        else
            // On Unix, realpath on the parent + exact entry lookup handles
            // case and Unicode normalization authoritatively.
            let entries = Directory.EnumerateFileSystemEntries(targetParent) |> Seq.toList

            match entries |> List.tryFind (fun p -> String.Equals(Path.GetFileName p, skillName, StringComparison.Ordinal)) with
            | Some exact -> Some exact
            | None ->
                match entries |> List.tryFind (fun p -> String.Equals(Path.GetFileName p, skillName, StringComparison.OrdinalIgnoreCase)) with
                | Some caseMatch -> Some caseMatch
                | None ->
                    let normSkill = skillName.Normalize(Text.NormalizationForm.FormC)

                    entries
                    |> List.tryFind (fun p ->
                        String.Equals(
                            (Path.GetFileName p).Normalize(Text.NormalizationForm.FormC),
                            normSkill,
                            StringComparison.OrdinalIgnoreCase
                        ))
                    |> Option.orElse (Some candidate)

let private splitRawPath (path: string) : string * string list =
    let cleaned = stripWindowsExtendedPrefix path
    let root = Path.GetPathRoot cleaned

    let rootNorm =
        if String.IsNullOrEmpty root then
            ""
        elif root.Length >= 2 && root.[1] = ':' then
            Char.ToUpperInvariant(root.[0]).ToString() + root.Substring 1
        else
            root

    let remainder =
        if String.IsNullOrEmpty root then cleaned
        else cleaned.Substring root.Length

    let segments =
        remainder.Split(
            [| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |],
            StringSplitOptions.RemoveEmptyEntries
        )
        |> Array.toList

    rootNorm, segments

let private popSegment (root: string) (acc: string) : string =
    let trimmed = Path.TrimEndingDirectorySeparator acc

    if String.Equals(trimmed, Path.TrimEndingDirectorySeparator root, StringComparison.Ordinal) then
        root
    else
        match Path.GetDirectoryName trimmed with
        | null
        | "" -> root
        | parent -> parent

let private canonicalizeExistingCase (resolvedPath: string) : string =
    let root, segments = splitRawPath resolvedPath

    let rec loop (acc: string) (remaining: string list) =
        match remaining with
        | [] -> Path.TrimEndingDirectorySeparator acc
        | seg :: rest ->
            let next =
                try
                    match resolveExistingEntry acc seg with
                    | Some actual -> actual
                    | None -> Path.Combine(acc, seg)
                with _ ->
                    Path.Combine(acc, seg)

            loop next rest

    loop root segments

let private canonicalizeLongestExistingPrefix (walkedPath: string) : string =
    if OperatingSystem.IsWindows() then
        canonicalizeExistingCase walkedPath
    else
        let rec walkUp (current: string) (tail: string list) =
            match NativeUnix.tryRealPath current with
            | Some realPrefix ->
                tail
                |> List.fold (fun acc seg -> Path.Combine(acc, seg)) realPrefix
                |> Path.TrimEndingDirectorySeparator
            | None ->
                let parent = Path.GetDirectoryName current

                if String.IsNullOrEmpty parent || String.Equals(parent, current, StringComparison.Ordinal) then
                    Path.TrimEndingDirectorySeparator walkedPath
                else
                    walkUp parent (Path.GetFileName current :: tail)

        walkUp (Path.TrimEndingDirectorySeparator walkedPath) []

/// Walk raw path components from [baseDir] in filesystem order: resolve each
/// symlink component BEFORE processing subsequent `..` segments, then
/// canonicalize the longest existing prefix via the OS filesystem.
let private resolveFromBase (baseDir: string) (rawPath: string) : string =
    let cleaned = stripWindowsExtendedPrefix rawPath

    let startRoot, startSegments =
        if Path.IsPathRooted cleaned then
            splitRawPath cleaned
        else
            let bRoot, bSegs = splitRawPath baseDir
            let _, relSegs = splitRawPath cleaned
            bRoot, bSegs @ relSegs

    let rec walk (hops: int) (root: string) (acc: string) (segments: string list) =
        match segments with
        | [] -> Path.TrimEndingDirectorySeparator acc
        | "." :: rest -> walk hops root acc rest
        | ".." :: rest -> walk hops root (popSegment root acc) rest
        | seg :: rest ->
            let next = Path.Combine(acc, seg)

            match tryGetLinkTarget next with
            | Some linkTarget when hops < 40 ->
                let cleanedTarget = stripWindowsExtendedPrefix linkTarget

                if Path.IsPathRooted cleanedTarget then
                    let newRoot, targetSegs = splitRawPath cleanedTarget
                    walk (hops + 1) newRoot newRoot (targetSegs @ rest)
                else
                    let _, targetSegs = splitRawPath cleanedTarget
                    walk (hops + 1) root acc (targetSegs @ rest)
            | _ -> walk hops root next rest

    walk 0 startRoot startRoot startSegments
    |> canonicalizeLongestExistingPrefix

/// Resolve symlinks, `..` hops after symlink expansion, case, and Unicode
/// normalization along every existing component of [path], without requiring
/// the leaf component to exist.
let resolveRealPath (path: string) : string =
    resolveFromBase (Directory.GetCurrentDirectory()) path

let private canonicalPathsEqual (a: string) (b: string) : bool =
    if String.Equals(a, b, StringComparison.Ordinal) then
        true
    elif not (String.Equals(a, b, StringComparison.OrdinalIgnoreCase)) then
        false
    else
        String.Equals(canonicalizeExistingCase a, canonicalizeExistingCase b, StringComparison.Ordinal)

/// Canonical physical identity of a directory entry slot (resolving symlinks,
/// casing, and Unicode normalization in the parent directory, without
/// following a symlink at the leaf itself).
let entrySlotKey (path: string) : string =
    let cleaned = Path.TrimEndingDirectorySeparator(stripWindowsExtendedPrefix path)
    let parent = Path.GetDirectoryName cleaned
    let name = Path.GetFileName cleaned

    if String.IsNullOrEmpty name then
        resolveRealPath cleaned
    else
        let realParent =
            if String.IsNullOrEmpty parent then
                resolveRealPath (Directory.GetCurrentDirectory())
            else
                resolveRealPath parent

        let actualName =
            try
                match resolveExistingEntry realParent name with
                | Some actual -> Path.GetFileName actual
                | None -> name
            with _ ->
                name

        Path.Combine(realParent, actualName)

/// Resolve a symlink's [rawTarget] relative to the physical containing
/// directory of [targetParent], walking symlink components before `..` hops.
let resolveLinkDestination (targetParent: string) (rawTarget: string) : string =
    let realParent = resolveRealPath targetParent
    resolveFromBase realParent rawTarget

let isSameOrInside (candidate: string) (root: string) : bool =
    let withSep (p: string) =
        if p.EndsWith(Path.DirectorySeparatorChar) then p
        else p + Path.DirectorySeparatorChar.ToString()

    if String.Equals(candidate, root, StringComparison.Ordinal)
       || candidate.StartsWith(withSep root, StringComparison.Ordinal) then
        true
    elif String.Equals(candidate, root, StringComparison.OrdinalIgnoreCase)
         || candidate.StartsWith(withSep root, StringComparison.OrdinalIgnoreCase) then
        let canonCandidate = canonicalizeExistingCase candidate
        let canonRoot = canonicalizeExistingCase root

        String.Equals(canonCandidate, canonRoot, StringComparison.Ordinal)
        || canonCandidate.StartsWith(withSep canonRoot, StringComparison.Ordinal)
    else
        false

/// Read-only inspection of [target], without following a symlink at [target],
/// using volume lookup semantics to detect entries whose spelling differs.
let inspect (target: string) : TargetEntry =
    let parent = Path.GetDirectoryName target
    let name = Path.GetFileName target

    if String.IsNullOrEmpty parent || String.IsNullOrEmpty name then
        Missing
    else
        match resolveExistingEntry parent name with
        | None -> Missing
        | Some actualPath ->
            match tryGetLinkTarget actualPath with
            | Some link -> Link link
            | None ->
                if isRealDirectory actualPath then
                    RealDir(File.Exists(Path.Combine(actualPath, "SKILL.md")))
                else
                    File

/// Pure ownership & safety decision for unsyncing one (target, skillName) slot.
let decide
    (targetParent: string)
    (targetPath: string)
    (protectedSourcePaths: string list)
    (selectedSourcePaths: string list)
    (allowCopyRemoval: bool)
    (otherOwners: string list)
    (entry: TargetEntry)
    : UnsyncDecision =
    match entry with
    | Missing -> NotInstalled
    | Link rawTarget ->
        let resolvedLink = resolveLinkDestination targetParent rawTarget
        let targetSlot = entrySlotKey targetPath

        let selfSlots, externalSelected =
            selectedSourcePaths
            |> List.partition (fun p -> canonicalPathsEqual (entrySlotKey p) targetSlot)

        let matchesSelected =
            externalSelected
            |> List.map resolveRealPath
            |> List.exists (canonicalPathsEqual resolvedLink)

        if matchesSelected then
            Remove RemovedKind.Link
        elif not (List.isEmpty selfSlots) then
            Skip IsSourceDirectory
        else
            Skip(LinkedElsewhere resolvedLink)
    | RealDir hasSkillMd ->
        let realTarget = resolveRealPath targetPath

        let overlapsSource =
            protectedSourcePaths
            |> List.map resolveRealPath
            |> List.exists (fun srcPath -> isSameOrInside realTarget srcPath || isSameOrInside srcPath realTarget)

        if overlapsSource then
            Skip IsSourceDirectory
        elif not hasSkillMd then
            Skip NotASkillDir
        elif not allowCopyRemoval then
            Skip CopyNotOwnedBySelectedSource
        elif List.isEmpty otherOwners then
            Remove RemovedKind.Copy
        else
            Skip(AmbiguousCopy otherOwners)
    | File -> Skip NotADirectory

let private unlinkOnly (path: string) : Result<unit, string> =
    match tryGetLinkTarget path with
    | None -> Error "target entry changed before removal (no longer a symlink)"
    | Some _ ->
        try
            File.Delete path
            Ok()
        with :? UnauthorizedAccessException ->
            // On Windows, File.Delete rejects directory symlinks;
            // Directory.Delete(path, false) removes only the reparse point.
            Directory.Delete(path, recursive = false)
            Ok()

let private deleteRealDirOnly (path: string) : Result<unit, string> =
    if Option.isSome (tryGetLinkTarget path) then
        Error "target entry changed before removal (replaced by a symlink)"
    elif not (isRealDirectory path) then
        Error "target entry changed before removal (no longer a directory)"
    else
        Directory.Delete(path, recursive = true)
        Ok()

/// Apply a previously computed unsync decision. Link removals only unlink
/// symlinks and never fall back to recursive deletion.
let apply (targetPath: string) (decision: UnsyncDecision) : Result<unit, string> =
    let actualPath =
        let parent = Path.GetDirectoryName targetPath
        let name = Path.GetFileName targetPath

        if String.IsNullOrEmpty parent || String.IsNullOrEmpty name then
            targetPath
        else
            resolveExistingEntry parent name |> Option.defaultValue targetPath

    match decision with
    | Remove RemovedKind.Link -> unlinkOnly actualPath
    | Remove RemovedKind.Copy -> deleteRealDirOnly actualPath
    | NotInstalled
    | Skip _ -> Ok()

/// Find dangling symlinks directly inside [targetParent] whose resolved
/// destination sits under [sourceRoot] and no longer exists on disk.
let discoverStaleLinks (targetParent: string) (sourceRoot: string) : StaleLink list =
    if not (Directory.Exists targetParent) then
        []
    else
        let realSourceRoot = resolveRealPath sourceRoot
        let realTargetParent = resolveRealPath targetParent

        if isSameOrInside realTargetParent realSourceRoot then
            []
        else
            Directory.EnumerateFileSystemEntries(targetParent)
            |> Seq.sort
            |> Seq.choose (fun entryPath ->
                match tryGetLinkTarget entryPath with
                | None -> None
                | Some rawTarget ->
                    let resolved = resolveLinkDestination targetParent rawTarget

                    if not (Directory.Exists resolved)
                       && not (File.Exists resolved)
                       && isSameOrInside resolved realSourceRoot
                       && not (String.Equals(resolved, realSourceRoot, StringComparison.Ordinal)) then
                        Some
                            { SkillName = Path.GetFileName entryPath
                              ResolvedTarget = resolved }
                    else
                        None)
            |> Seq.toList
