// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

module Targets

open Argu
open System
open System.IO
open Bullseye
open CommandLine
open Fake.Tools.Git
open ProcNet
open System

type OS =
    | OSX
    | Windows
    | Linux

let getOS = 
    match int Environment.OSVersion.Platform with
    | 4 | 128 -> Linux
    | 6       -> OSX
    | _       -> Windows
    
let execWithTimeout binary args timeout =
    let opts = ExecArguments(binary, args |> List.toArray, Timeout=timeout)
    let options = args |> String.concat " "
    printfn ":: Running command: %s %s" binary options
    Proc.Exec(opts)

let exec binary args =
    execWithTimeout binary args (Nullable(TimeSpan.FromMinutes 10.))
    
// https://github.com/dotnet/sdk/issues/53783: with an empty tool resolver cache, as on a fresh CI runner, the
// restore of a manifest with a RID-specific tool fails with "The command ... is not contained in the package ...".
// The first attempt fills the cache, so the second one succeeds.
let private restoreTools =
    lazy(
        try exec "dotnet" ["tool"; "restore"]
        with :? ProcExecException -> exec "dotnet" ["tool"; "restore"]
    )
let private currentVersion =
    lazy(
        restoreTools.Value |> ignore
        let r = Proc.Start("dotnet", "minver", "-p", "canary.0", "-m", "2.0")
        let o = r.ConsoleOut |> Seq.find (fun l -> not(l.Line.StartsWith "MinVer:"))
        o.Line
    )
let private currentVersionInformational =
    lazy(
        match Paths.IncludeGitHashInInformational with
        | false -> currentVersion.Value
        | true -> sprintf "%s+%s" currentVersion.Value (Information.getCurrentSHA1( "."))
    )

let private clean (arguments:ParseResults<Arguments>) =
    if (Paths.Output.Exists) then Paths.Output.Delete (true)
    exec "dotnet" ["clean"] |> ignore
    
let private build (arguments:ParseResults<Arguments>) = exec "dotnet" ["build"; "-c"; "Release"] |> ignore

let private pristineCheck (arguments:ParseResults<Arguments>) =
    let doCheck = arguments.TryGetResult CleanCheckout |> Option.defaultValue true
    match doCheck, Information.isCleanWorkingCopy "." with
    | _, true  -> printfn "The checkout folder does not have pending changes, proceeding"
    | false, _ -> printf "Checkout is dirty but -c was specified to ignore this"
    | _ -> failwithf "The checkout folder has pending changes, aborting"

let private test (arguments:ParseResults<Arguments>) =
    let loggerArg = "--logger:GithubActions" 
    let tfmArgs =
        if getOS = OS.Windows then [] else ["-f"; "net10.0"]
    exec "dotnet" (["test"; "-c"; "Release"; loggerArg] @ tfmArgs) |> ignore

let private generatePackages (arguments:ParseResults<Arguments>) =
    let output = Paths.RootRelative Paths.Output.FullName
    exec "dotnet" ["pack"; "-c"; "Release"; "-o"; output] |> ignore
    
let private validatePackages (arguments:ParseResults<Arguments>) =
    let output = Paths.RootRelative <| Paths.Output.FullName
    let nugetPackages =
        Paths.Output.GetFiles("*.nupkg") |> Seq.sortByDescending(fun f -> f.CreationTimeUtc)
        |> Seq.map (fun p -> Paths.RootRelative p.FullName)
        
    let jenkinsOnWindowsArgs =
        if Fake.Core.Environment.hasEnvironVar "JENKINS_URL" && Fake.Core.Environment.isWindows then ["-r"; "true"] else []
    
    // nupkg-validator targets net10.0 and loads every lib/<tfm> assembly of the package, so on a net10.0 runtime it cannot read
    // the net11.0 one. Let it run on the newest runtime that is installed, the prerelease one the SDK pin brings included.
    Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "LatestMajor")
    Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD_TO_PRERELEASE", "1")

    let args = ["-v"; currentVersionInformational.Value; "-k"; Paths.SignKey; "-t"; output] @ jenkinsOnWindowsArgs
    nugetPackages |> Seq.iter (fun p -> exec "dotnet" (["nupkg-validator"; p] @ args) |> ignore)

let private apiArgs (mode:string list) =
    let projects =
        [ "src/Elastic.Transport/Elastic.Transport.csproj"
          "src/Elastic.Transport.VirtualizedCluster/Elastic.Transport.VirtualizedCluster.csproj" ]
        |> List.collect (fun p -> ["--project"; p])
    ["assembly-differ"; "api"] @ mode @ projects

// writes the public API of the Release build to api/, run it after an intended API change and commit the result
let private writeApi (arguments:ParseResults<Arguments>) =
    restoreTools.Value |> ignore
    exec "dotnet" ["build"; "-c"; "Release"] |> ignore
    exec "dotnet" (apiArgs ["-o"; "api"]) |> ignore

// fails when api/ no longer matches the Release build
let private verifyApi (arguments:ParseResults<Arguments>) =
    restoreTools.Value |> ignore
    exec "dotnet" ["build"; "-c"; "Release"] |> ignore
    exec "dotnet" (apiArgs ["--verify"; "api"]) |> ignore

let private generateReleaseNotes (arguments:ParseResults<Arguments>) =
    let currentVersion = currentVersion.Value
    let output =
        Paths.RootRelative <| Path.Combine(Paths.Output.FullName, sprintf "release-notes-%s.md" currentVersion)
    let tokenArgs =
        match arguments.TryGetResult Token with
        | None -> []
        | Some token -> ["--token"; token;]
    let releaseNotesArgs =
        ["generate"]
        @ (Paths.Repository.Split("/") |> Seq.toList)
        @ ["--version"; currentVersion
           "--label"; "enhancement=New Features"
           "--label"; "bug=Bug Fixes"
           "--label"; "documentation=Docs Improvements"
        ] @ tokenArgs
        @ ["--output"; output]
        
    exec "dotnet" (["release-notes"] @ releaseNotesArgs) |> ignore

let private createReleaseOnGithub (arguments:ParseResults<Arguments>) =
    let currentVersion = currentVersion.Value
    let tokenArgs =
        match arguments.TryGetResult Token with
        | None -> []
        | Some token -> ["--token"; token;]
    let releaseNotes = Paths.RootRelative <| Path.Combine(Paths.Output.FullName, sprintf "release-notes-%s.md" currentVersion)
    let breakingChanges =
        let breakingChangesDocs = Paths.Output.GetFiles("breaking-changes-*.md")
        breakingChangesDocs 
        |> Seq.map(fun f -> ["--body"; Paths.RootRelative f.FullName])
        |> Seq.collect id
        |> Seq.toList
    let releaseArgs =
        ["create-release"]
        @ (Paths.Repository.Split("/") |> Seq.toList)
        @ ["--version"; currentVersion
           "--body"; releaseNotes; 
        ] @ breakingChanges @ tokenArgs
        
    exec "dotnet" (["release-notes"] @ releaseArgs) |> ignore
    
let private release (arguments:ParseResults<Arguments>) = printfn "release"
    
let private publish (arguments:ParseResults<Arguments>) = printfn "publish" 

let Setup (parsed:ParseResults<Arguments>) (subCommand:Arguments) =
    let step (name:string) action = Targets.Target(name, new Action(fun _ -> action(parsed)))
    
    let cmd (name:string) commandsBefore steps action =
        let singleTarget = (parsed.TryGetResult SingleTarget |> Option.defaultValue false)
        let deps =
            match (singleTarget, commandsBefore) with
            | (true, _) -> [] 
            | (_, Some d) -> d
            | _ -> []
        let steps = steps |> Option.defaultValue []
        Targets.Target(name, deps @ steps, Action(action))
        
    step Clean.Name clean
    cmd Build.Name None (Some [Clean.Name]) <| fun _ -> build parsed
    
    cmd Test.Name (Some [Build.Name;]) None <| fun _ -> test parsed
    
    step PristineCheck.Name pristineCheck
    step GeneratePackages.Name generatePackages 
    step ValidatePackages.Name validatePackages 
    step GenerateReleaseNotes.Name generateReleaseNotes
    step Api.Name writeApi
    step VerifyApi.Name verifyApi
    cmd Release.Name
        (Some [PristineCheck.Name; Test.Name;])
        (Some [GeneratePackages.Name; ValidatePackages.Name; GenerateReleaseNotes.Name; VerifyApi.Name])
        <| fun _ -> release parsed
        
    step CreateReleaseOnGithub.Name createReleaseOnGithub 
    cmd Publish.Name
        (Some [Release.Name])
        (Some [CreateReleaseOnGithub.Name; ])
        <| fun _ -> publish parsed
