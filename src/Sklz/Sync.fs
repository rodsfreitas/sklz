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
    | Link of expectedRawTarget: string
    | Copy of expectedIdentity: (uint64 * uint64) option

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

    [<DllImport("libc", EntryPoint = "access", SetLastError = true)>]
    extern int private access(string path, int mode)

    [<DllImport("libc", EntryPoint = "stat", SetLastError = true)>]
    extern int private statDarwinArm64(string path, byte[] buf)

    [<DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)>]
    extern int private statDarwinX64(string path, byte[] buf)

    [<DllImport("libc", EntryPoint = "statx", SetLastError = true)>]
    extern int private statxLinux(int dirfd, string pathname, int flags, uint32 mask, byte[] buf)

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

    /// Returns Ok true if path exists & ancestors are traversable, Ok false if
    /// genuinely missing (ENOENT/ENOTDIR), or Error on permission/access errors.
    let checkAccess (path: string) : Result<bool, string> =
        if access (path, 0) = 0 then
            Ok true
        else
            let err = Marshal.GetLastPInvokeError()

            match err with
            | 2
            | 20 -> Ok false
            | 1
            | 13 -> Error $"Permission denied accessing '{path}'."
            | other -> Error $"Cannot access '{path}' (errno {other})."

    /// Return (device, inode) for an existing path (following symlinks) so
    /// bind mounts and aliases can be identified by kernel filesystem identity.
    let tryFileIdentity (path: string) : (uint64 * uint64) option =
        try
            if OperatingSystem.IsMacOS() then
                let buf = Array.zeroCreate<byte> 256

                let rc =
                    if RuntimeInformation.ProcessArchitecture = Architecture.X64 then
                        statDarwinX64 (path, buf)
                    else
                        statDarwinArm64 (path, buf)

                if rc = 0 then
                    let dev = uint64 (BitConverter.ToUInt32(buf, 0))
                    let ino = BitConverter.ToUInt64(buf, 8)
                    Some(dev, ino)
                else
                    None
            elif OperatingSystem.IsLinux() then
                let buf = Array.zeroCreate<byte> 256
                let atFdcwd = -100
                let statxIno = 0x00000100u

                if statxLinux (atFdcwd, path, 0, statxIno, buf) = 0 then
                    let mask = BitConverter.ToUInt32(buf, 0)

                    if (mask &&& statxIno) <> 0u then
                        let ino = BitConverter.ToUInt64(buf, 32)
                        let devMajor = BitConverter.ToUInt32(buf, 136)
                        let devMinor = BitConverter.ToUInt32(buf, 140)
                        let dev = (uint64 devMajor <<< 32) ||| uint64 devMinor
                        Some(dev, ino)
                    else
                        None
                else
                    None
            else
                None
        with _ ->
            None

let stripWindowsExtendedPrefix (path: string) =
    if path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) then
        @"\\" + path.Substring 8
    elif path.StartsWith(@"\\?\", StringComparison.Ordinal) then
        path.Substring 4
    else
        path

/// Normalize a configured path using the exact lexical rules .NET filesystem
/// APIs use (collapsing `..` lexically via GetFullPath before canonicalizing).
let normalizeConfiguredPath (path: string) : string =
    Path.TrimEndingDirectorySeparator(Path.GetFullPath(stripWindowsExtendedPrefix path))

/// Check whether [path] exists (Ok true), is genuinely missing (Ok false), or
/// cannot be checked due to permission/access errors (Error).
let checkPathExistence (path: string) : Result<bool, string> =
    let full = normalizeConfiguredPath path

    if not (OperatingSystem.IsWindows()) then
        NativeUnix.checkAccess full
    else
        if Directory.Exists full || File.Exists full then
            Ok true
        else
            let rec findNearestExisting (current: string) =
                let parent = Path.GetDirectoryName current

                if String.IsNullOrEmpty parent || String.Equals(parent, current, StringComparison.Ordinal) then
                    None
                elif Directory.Exists parent then
                    Some parent
                else
                    findNearestExisting parent

            match findNearestExisting full with
            | None -> Ok false
            | Some parent ->
                try
                    Directory.EnumerateFileSystemEntries(parent) |> Seq.truncate 1 |> Seq.length |> ignore
                    Ok false
                with ex ->
                    Error ex.Message

/// Check whether a configured source or target directory exists and is
/// readable. Distinguishes genuinely absent directories (Ok false) from
/// inaccessible directories or non-traversable ancestors (Error).
let checkDirectoryAccess (path: string) : Result<bool, string> =
    let full = normalizeConfiguredPath path

    match checkPathExistence full with
    | Error msg -> Error msg
    | Ok false -> Ok false
    | Ok true ->
        if Directory.Exists full then
            try
                Directory.EnumerateFileSystemEntries(full) |> Seq.truncate 1 |> Seq.length |> ignore
                Ok true
            with ex ->
                Error ex.Message
        else
            Ok false

let tryFileIdentity (path: string) : (uint64 * uint64) option =
    if OperatingSystem.IsWindows() then
        None
    else
        NativeUnix.tryFileIdentity path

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

/// Pick the entry inside [entries] that the filesystem actually resolved
/// [candidate] to — preferring kernel realpath / exact NFC match before any
/// case-insensitive fallback so case-sensitive, normalization-insensitive
/// volumes never select the wrong entry.
let private selectResolvedEntry (candidate: string) (skillName: string) (entries: string list) : string option =
    match entries |> List.tryFind (fun p -> String.Equals(Path.GetFileName p, skillName, StringComparison.Ordinal)) with
    | Some exact -> Some exact
    | None ->
        let byKernelName =
            if not (OperatingSystem.IsWindows()) && Option.isNone (tryGetLinkTarget candidate) then
                match NativeUnix.tryRealPath candidate with
                | Some realCandidate ->
                    let realName = Path.GetFileName realCandidate
                    entries |> List.tryFind (fun p -> String.Equals(Path.GetFileName p, realName, StringComparison.Ordinal))
                | None -> None
            else
                None

        match byKernelName with
        | Some hit -> Some hit
        | None ->
            let normSkill = skillName.Normalize(Text.NormalizationForm.FormC)

            match entries
                  |> List.tryFind (fun p ->
                      String.Equals((Path.GetFileName p).Normalize(Text.NormalizationForm.FormC), normSkill, StringComparison.Ordinal)) with
            | Some exactNfc -> Some exactNfc
            | None ->
                match entries |> List.tryFind (fun p -> String.Equals(Path.GetFileName p, skillName, StringComparison.OrdinalIgnoreCase)) with
                | Some caseMatch -> Some caseMatch
                | None ->
                    entries
                    |> List.tryFind (fun p ->
                        String.Equals(
                            (Path.GetFileName p).Normalize(Text.NormalizationForm.FormC),
                            normSkill,
                            StringComparison.OrdinalIgnoreCase
                        ))
                    |> Option.orElse (Some candidate)

/// Resolve [skillName] inside [targetParent] using the volume's own lookup
/// semantics (O(1) syscall first) and returning the on-disk entry path so
/// case-insensitive and normalization-insensitive volumes match the exact entry
/// the filesystem resolved.
let resolveExistingEntry (targetParent: string) (skillName: string) : string option =
    if not (Directory.Exists targetParent) then
        None
    else
        let candidate = Path.Combine(targetParent, skillName)

        if not (volumeSeesEntry candidate) then
            None
        else
            let entries = Directory.EnumerateFileSystemEntries(targetParent) |> Seq.toList
            selectResolvedEntry candidate skillName entries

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

let private resolveWindowsLinks (walkedPath: string) : string =
    let rec walk (hops: int) (root: string) (acc: string) (segments: string list) =
        match segments with
        | [] -> Path.TrimEndingDirectorySeparator acc
        | "." :: rest -> walk hops root acc rest
        | ".." :: rest -> walk hops root (popSegment root acc) rest
        | seg :: rest ->
            let next = Path.Combine(acc, seg)

            let resolvedLink =
                if hops >= 40 then
                    None
                else
                    try
                        let attrs = File.GetAttributes next

                        if not (attrs.HasFlag FileAttributes.ReparsePoint) then
                            None
                        else
                            match DirectoryInfo(next).ResolveLinkTarget(true) with
                            | null ->
                                match FileInfo(next).ResolveLinkTarget(true) with
                                | null -> tryGetLinkTarget next
                                | target -> Some target.FullName
                            | target -> Some target.FullName
                    with _ ->
                        None

            match resolvedLink with
            | Some linkTarget ->
                let cleanedTarget = stripWindowsExtendedPrefix linkTarget

                if Path.IsPathRooted cleanedTarget then
                    let newRoot, targetSegs = splitRawPath cleanedTarget
                    walk (hops + 1) newRoot newRoot (targetSegs @ rest)
                else
                    let _, targetSegs = splitRawPath cleanedTarget
                    walk (hops + 1) root acc (targetSegs @ rest)
            | None -> walk hops root next rest

    let root, segments = splitRawPath walkedPath
    walk 0 root root segments

let private canonicalizeLongestExistingPrefix (walkedPath: string) : string =
    if OperatingSystem.IsWindows() then
        resolveWindowsLinks walkedPath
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
/// Used for raw symlink link targets (which kernels resolve symlink-before-..).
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

/// Resolve a configured/API path consistently with .NET's lexical path
/// normalization, then canonicalize symlinks, junctions, casing, and Unicode
/// normalization along every existing component.
let resolveRealPath (path: string) : string =
    path |> normalizeConfiguredPath |> canonicalizeLongestExistingPrefix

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
    let full = normalizeConfiguredPath path
    let parent = Path.GetDirectoryName full
    let name = Path.GetFileName full

    if String.IsNullOrEmpty name then
        resolveRealPath full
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

/// Fast slot key when [knownOnDiskPath] already has its exact on-disk filename
/// (e.g. from Scanner.scan or a prebuilt TargetDirIndex), avoiding re-listing
/// the parent directory.
let fastEntrySlotKey (knownOnDiskPath: string) : string =
    let full = normalizeConfiguredPath knownOnDiskPath
    let parent = Path.GetDirectoryName full
    let name = Path.GetFileName full

    if String.IsNullOrEmpty name || String.IsNullOrEmpty parent then
        resolveRealPath full
    else
        Path.Combine(resolveRealPath parent, name)

/// Collect the slot key of [configuredPath] AND every symlink prefix along
/// [configuredPath] that is required to reach it.
let collectRequiredLinkSlots (configuredPath: string) : string list =
    let full = normalizeConfiguredPath configuredPath
    let root, segments = splitRawPath full

    let rec walk (acc: string) (remaining: string list) (slots: string list) =
        match remaining with
        | [] -> slots
        | seg :: rest ->
            let next = Path.Combine(acc, seg)

            let nextSlots =
                if List.isEmpty rest || Option.isSome (tryGetLinkTarget next) then
                    entrySlotKey next :: slots
                else
                    slots

            walk next rest nextSlots

    walk root segments [] |> List.distinct

/// Pre-indexed directory listing for one target root so entry lookup and slot
/// keying across thousands of skills require only one directory enumeration.
type TargetDirIndex =
    { Parent: string
      RealParent: string
      ExactEntries: Map<string, string>
      CaseEntries: Map<string, string list>
      NfcEntries: Map<string, string list> }

let buildTargetDirIndex (targetParent: string) : TargetDirIndex =
    let normalizedParent = normalizeConfiguredPath targetParent

    let realParent =
        let resolved = resolveRealPath normalizedParent
        if OperatingSystem.IsWindows() then canonicalizeExistingCase resolved else resolved

    let entries =
        if Directory.Exists normalizedParent then
            Directory.EnumerateFileSystemEntries(normalizedParent) |> Seq.toList
        else
            []

    let exact =
        entries
        |> List.map (fun p -> Path.GetFileName p, p)
        |> Map.ofList

    let byCase =
        entries
        |> List.groupBy (fun p -> (Path.GetFileName p).ToLowerInvariant())
        |> Map.ofList

    let byNfc =
        entries
        |> List.groupBy (fun p -> (Path.GetFileName p).Normalize(Text.NormalizationForm.FormC).ToLowerInvariant())
        |> Map.ofList

    { Parent = normalizedParent
      RealParent = realParent
      ExactEntries = exact
      CaseEntries = byCase
      NfcEntries = byNfc }

let resolveIndexedEntry (index: TargetDirIndex) (skillName: string) : string option =
    match Map.tryFind skillName index.ExactEntries with
    | Some exact -> Some exact
    | None ->
        let caseKey = skillName.ToLowerInvariant()
        let nfcKey = skillName.Normalize(Text.NormalizationForm.FormC).ToLowerInvariant()

        let candidates =
            match Map.tryFind caseKey index.CaseEntries with
            | Some hits -> hits
            | None -> Map.tryFind nfcKey index.NfcEntries |> Option.defaultValue []

        if List.isEmpty candidates then
            None
        else
            let candidatePath = Path.Combine(index.Parent, skillName)

            if volumeSeesEntry candidatePath then
                selectResolvedEntry candidatePath skillName candidates
            else
                None

let indexedSlotKey (index: TargetDirIndex) (skillName: string) : string =
    let actualName =
        match resolveIndexedEntry index skillName with
        | Some actual -> Path.GetFileName actual
        | None -> skillName

    Path.Combine(index.RealParent, actualName)

let inspectIndexed (index: TargetDirIndex) (skillName: string) : string option * TargetEntry =
    match resolveIndexedEntry index skillName with
    | None -> None, Missing
    | Some actualPath ->
        match tryGetLinkTarget actualPath with
        | Some link -> Some actualPath, Link link
        | None ->
            if isRealDirectory actualPath then
                Some actualPath, RealDir(File.Exists(Path.Combine(actualPath, "SKILL.md")))
            else
                Some actualPath, File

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

let private ancestorIdentities (path: string) : Set<uint64 * uint64> =
    let rec walk (acc: Set<uint64 * uint64>) (current: string) =
        let nextAcc =
            match tryFileIdentity current with
            | Some id -> Set.add id acc
            | None -> acc

        let parent = Path.GetDirectoryName current

        if String.IsNullOrEmpty parent || String.Equals(parent, current, StringComparison.Ordinal) then
            nextAcc
        else
            walk nextAcc parent

    walk Set.empty (Path.TrimEndingDirectorySeparator path)

/// Precomputed source protection index built once per unsync batch so copy and
/// link protection checks run in O(1)/O(depth) rather than scanning every
/// source for every target entry.
type SourceProtectionIndex =
    { ProtectedLinkSlots: Set<string>
      ProtectedRealPaths: string list
      ProtectedIds: Set<uint64 * uint64>
      ProtectedAncestorIds: Set<uint64 * uint64> }

let buildSourceProtectionIndex (configuredSourceRoots: string list) (scannedSkillPaths: string list) : SourceProtectionIndex =
    let linkSlots =
        configuredSourceRoots
        |> List.collect collectRequiredLinkSlots
        |> Set.ofList

    let allRealPaths =
        (configuredSourceRoots @ scannedSkillPaths)
        |> List.map resolveRealPath
        |> List.distinct

    let protectedIds =
        allRealPaths
        |> List.choose tryFileIdentity
        |> Set.ofList

    let protectedAncestorIds =
        allRealPaths
        |> List.fold (fun acc p -> Set.union acc (ancestorIdentities p)) Set.empty

    { ProtectedLinkSlots = linkSlots
      ProtectedRealPaths = allRealPaths
      ProtectedIds = protectedIds
      ProtectedAncestorIds = protectedAncestorIds }

let private overlapsProtectedSource (protection: SourceProtectionIndex) (actualTargetPath: string) (realTarget: string) : bool =
    let pathOverlap =
        protection.ProtectedRealPaths
        |> List.exists (fun srcPath -> isSameOrInside realTarget srcPath || isSameOrInside srcPath realTarget)

    if pathOverlap then
        true
    else
        match tryFileIdentity actualTargetPath with
        | None -> false
        | Some targetId ->
            Set.contains targetId protection.ProtectedIds
            || Set.contains targetId protection.ProtectedAncestorIds
            || not (Set.isEmpty (Set.intersect protection.ProtectedIds (ancestorIdentities actualTargetPath)))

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

/// Pure ownership & safety decision for unsyncing one (target, skillName) slot,
/// using precomputed protection and slot keys to avoid repeated directory scans.
let decideWithContext
    (targetParent: string)
    (actualTargetPath: string)
    (targetSlot: string)
    (protection: SourceProtectionIndex)
    (selectedSources: (string * string) list)
    (allowCopyRemoval: bool)
    (otherOwners: string list)
    (entry: TargetEntry)
    : UnsyncDecision =
    match entry with
    | Missing -> NotInstalled
    | Link rawTarget ->
        if Set.contains targetSlot protection.ProtectedLinkSlots
           || (protection.ProtectedLinkSlots |> Set.exists (canonicalPathsEqual targetSlot)) then
            Skip IsSourceDirectory
        else
            let resolvedLink = resolveLinkDestination targetParent rawTarget

            let selfSlots, externalSelected =
                selectedSources
                |> List.partition (fun (srcSlot, _) -> canonicalPathsEqual srcSlot targetSlot)

            let matchesSelected =
                externalSelected
                |> List.exists (fun (_, realSrc) -> canonicalPathsEqual resolvedLink realSrc)

            if matchesSelected then
                Remove(RemovedKind.Link rawTarget)
            elif not (List.isEmpty selfSlots) then
                Skip IsSourceDirectory
            else
                Skip(LinkedElsewhere resolvedLink)
    | RealDir hasSkillMd ->
        let realTarget = resolveRealPath actualTargetPath

        if overlapsProtectedSource protection actualTargetPath realTarget then
            Skip IsSourceDirectory
        elif not hasSkillMd then
            Skip NotASkillDir
        elif not allowCopyRemoval then
            Skip CopyNotOwnedBySelectedSource
        elif List.isEmpty otherOwners then
            Remove(RemovedKind.Copy(tryFileIdentity actualTargetPath))
        else
            Skip(AmbiguousCopy otherOwners)
    | File -> Skip NotADirectory

/// Convenience wrapper over [decideWithContext] for standalone callers/tests.
let decide
    (targetParent: string)
    (targetPath: string)
    (configuredSourceRoots: string list)
    (protectedSkillPaths: string list)
    (selectedSourcePaths: string list)
    (allowCopyRemoval: bool)
    (otherOwners: string list)
    (entry: TargetEntry)
    : UnsyncDecision =
    let protection = buildSourceProtectionIndex configuredSourceRoots protectedSkillPaths
    let targetSlot = entrySlotKey targetPath

    let selectedSources =
        selectedSourcePaths
        |> List.map (fun p -> entrySlotKey p, resolveRealPath p)

    decideWithContext targetParent targetPath targetSlot protection selectedSources allowCopyRemoval otherOwners entry

let private unlinkOnly (path: string) (expectedRawTarget: string) : Result<unit, string> =
    match tryGetLinkTarget path with
    | None -> Error "target entry changed before removal (no longer a symlink)"
    | Some currentRawTarget when not (String.Equals(currentRawTarget, expectedRawTarget, StringComparison.Ordinal)) ->
        Error "target entry changed before removal (symlink destination changed)"
    | Some _ ->
        try
            File.Delete path
            Ok()
        with :? UnauthorizedAccessException ->
            // On Windows, File.Delete rejects directory symlinks;
            // Directory.Delete(path, false) removes only the reparse point.
            Directory.Delete(path, recursive = false)
            Ok()

let private deleteRealDirOnly (path: string) (expectedIdentity: (uint64 * uint64) option) : Result<unit, string> =
    if Option.isSome (tryGetLinkTarget path) then
        Error "target entry changed before removal (replaced by a symlink)"
    elif not (isRealDirectory path) then
        Error "target entry changed before removal (no longer a directory)"
    else
        match expectedIdentity, tryFileIdentity path with
        | Some expectedId, Some currentId when expectedId <> currentId ->
            Error "target entry changed before removal (replaced by another directory)"
        | _ ->
            Directory.Delete(path, recursive = true)
            Ok()

/// Apply a previously computed unsync decision directly against [actualTargetPath].
/// Verifies the entry still matches the planned symlink destination or
/// directory identity before removing.
let applyExact (actualTargetPath: string) (decision: UnsyncDecision) : Result<unit, string> =
    match decision with
    | Remove(RemovedKind.Link expectedRawTarget) -> unlinkOnly actualTargetPath expectedRawTarget
    | Remove(RemovedKind.Copy expectedIdentity) -> deleteRealDirOnly actualTargetPath expectedIdentity
    | NotInstalled
    | Skip _ -> Ok()

let apply (targetPath: string) (decision: UnsyncDecision) : Result<unit, string> =
    let actualPath =
        let parent = Path.GetDirectoryName targetPath
        let name = Path.GetFileName targetPath

        if String.IsNullOrEmpty parent || String.IsNullOrEmpty name then
            targetPath
        else
            resolveExistingEntry parent name |> Option.defaultValue targetPath

    applyExact actualPath decision

/// Find dangling symlinks directly inside [targetParent] whose resolved
/// destination sits under [sourceRoot] and is confirmed missing on disk.
/// Returns Error if an entry's destination cannot be inspected due to permissions.
let discoverStaleLinks (targetParent: string) (sourceRoot: string) : Result<StaleLink list, string list> =
    if not (Directory.Exists targetParent) then
        Ok []
    else
        let realSourceRoot = resolveRealPath sourceRoot
        let realTargetParent = resolveRealPath targetParent

        if isSameOrInside realTargetParent realSourceRoot then
            Ok []
        else
            let results =
                Directory.EnumerateFileSystemEntries(targetParent)
                |> Seq.sort
                |> Seq.choose (fun entryPath ->
                    match tryGetLinkTarget entryPath with
                    | None -> None
                    | Some rawTarget ->
                        let resolved = resolveLinkDestination targetParent rawTarget

                        if isSameOrInside resolved realSourceRoot
                           && not (String.Equals(resolved, realSourceRoot, StringComparison.Ordinal)) then
                            match checkPathExistence resolved with
                            | Ok true -> None
                            | Ok false ->
                                Some(
                                    Ok
                                        { SkillName = Path.GetFileName entryPath
                                          ResolvedTarget = resolved }
                                )
                            | Error msg ->
                                Some(Error $"Cannot inspect link destination '{resolved}' for '{entryPath}': {msg}")
                        else
                            None)
                |> Seq.toList

            match results |> List.choose (function Error msg -> Some msg | Ok _ -> None) with
            | _ :: _ as errors -> Error(List.distinct errors)
            | [] -> results |> List.choose (function Ok item -> Some item | Error _ -> None) |> Ok
