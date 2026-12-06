// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

module Program

open System
open System.IO
open Nullean.Runna.Fs
open Proc.Fs

type Target =
    /// Clean known output locations
    | Clean
    /// Run build
    | Build
    /// Run build then tests
    | Test
    /// Build Release and write the public API to api/, run it after an intended API change
    | Api
    /// Build Release and fail when api/ does not match the public API
    | VerifyApi
    /// Run build, tests, and create and validate the packages shy of publishing them
    | Release
    /// Run the full release
    | Publish
    /// Undocumented, dependent target
    | PristineCheck
    /// Undocumented, dependent target
    | GeneratePackages
    /// Undocumented, dependent target
    | ValidatePackages

let private apiProjects =
    [ "src/Elastic.Transport/Elastic.Transport.csproj"
      "src/Elastic.Transport.Extensions.DependencyInjection/Elastic.Transport.Extensions.DependencyInjection.csproj"
      "src/Elastic.Transport.Extensions.Http/Elastic.Transport.Extensions.Http.csproj"
      "src/Elastic.Transport.VirtualizedCluster/Elastic.Transport.VirtualizedCluster.csproj" ]
    |> List.collect (fun p -> ["--project"; p])

[<EntryPoint>]
let main argv =
    // make sure we run from the root of the repository, wherever the build was started
    Paths.Root |> ignore

    let app = RunnaApp<Target>("./build.sh", None)
    let cleanCheckout =
        app.Option<bool>("--clean-checkout", short = "-c", desc = "Skip the clean checkout check that guards the release/publish targets: -c false", defaultValue = true)

    // https://github.com/dotnet/sdk/issues/53783: with an empty tool resolver cache, as on a fresh CI runner, the
    // restore of a manifest with a RID-specific tool fails with "The command ... is not contained in the package ...".
    // The first attempt fills the cache, so the second one succeeds. Each target that runs a tool starts with it.

    app.Bind <| function
        | Clean ->
            target [] {
                if Paths.Output.Exists then Paths.Output.Delete true
                sh $"dotnet clean" }

        | Build ->
            target [Clean] { sh $"dotnet build -c Release" }

        | Test ->
            target [Build] {
                // the tests of net10.0 are the ones that run everywhere, Windows adds the .NET Framework ones
                let tfm = if OperatingSystem.IsWindows() then [] else ["--framework"; "net10.0"]
                sh $"dotnet test --solution Elastic.Transport.slnx -c Release {tfm}" }

        | PristineCheck ->
            step [] {
                let! status = text $"git status --porcelain"
                match cleanCheckout.Value, String.IsNullOrWhiteSpace status with
                | _, true -> printfn "The checkout folder does not have pending changes, proceeding"
                | false, _ -> printfn "Checkout is dirty but -c false was specified to ignore this"
                | _ -> failwith "The checkout folder has pending changes, aborting" }

        | GeneratePackages ->
            step [] {
                let output = Paths.RootRelative Paths.Output.FullName
                sh $"dotnet pack -c Release -o {output}" }

        | ValidatePackages ->
            step [] {
                let! restored = succeeds $"dotnet tool restore"
                if not restored then sh $"dotnet tool restore"
                // the version MinVer derives, without its own diagnostics lines
                let! minver = lines $"dotnet minver -p canary.0 -m 2.0"
                let version = minver |> List.find (fun l -> not (l.StartsWith "MinVer:"))
                let! sha = text $"git rev-parse HEAD"
                let informational = if Paths.IncludeGitHashInInformational then sprintf "%s+%s" version sha else version

                let output = Paths.RootRelative Paths.Output.FullName
                let packages =
                    Paths.Output.GetFiles("*.nupkg")
                    |> Seq.sortByDescending (fun f -> f.CreationTimeUtc)
                    |> Seq.map (fun p -> Paths.RootRelative p.FullName)
                    |> Seq.toList
                let jenkinsOnWindows =
                    if not (isNull (Environment.GetEnvironmentVariable "JENKINS_URL")) && OperatingSystem.IsWindows()
                    then ["-r"; "true"] else []

                // nupkg-validator targets net10.0 and loads every lib/<tfm> assembly of the package, so on a net10.0 runtime it
                // cannot read the net11.0 one. Let it run on the newest runtime that is installed, the prerelease one the SDK pin
                // brings included.
                Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "LatestMajor")
                Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD_TO_PRERELEASE", "1")

                for package in packages do
                    sh $"dotnet nupkg-validator {package} -v {informational} -k {Paths.SignKey} -t {output} {jenkinsOnWindows}" }

        | Api ->
            target [] {
                let! restored = succeeds $"dotnet tool restore"
                if not restored then sh $"dotnet tool restore"
                sh $"dotnet build -c Release"
                sh $"dotnet assembly-differ api -o api {apiProjects}" }

        | VerifyApi ->
            target [] {
                let! restored = succeeds $"dotnet tool restore"
                if not restored then sh $"dotnet tool restore"
                sh $"dotnet build -c Release"
                sh $"dotnet assembly-differ api --verify api {apiProjects}" }

        | Release ->
            command {
                requires [PristineCheck; Test]
                composes [GeneratePackages; ValidatePackages; VerifyApi] }

        | Publish ->
            command {
                requires [Release]
                composes [] }

    app.RunAsync(argv).GetAwaiter().GetResult()
