{
  description = "lazyport: a btop-style TUI showing which process listens on which port";

  inputs.nixpkgs.url = "github:NixOS/nixpkgs/nixpkgs-unstable";

  outputs = { self, nixpkgs }:
    let
      systems = [ "aarch64-darwin" "x86_64-darwin" "aarch64-linux" "x86_64-linux" ];
      forAllSystems = f: nixpkgs.lib.genAttrs systems (system: f nixpkgs.legacyPackages.${system});
      sdkFor = pkgs: pkgs.dotnetCorePackages.sdk_10_0;
    in
    {
      devShells = forAllSystems (pkgs:
        let dotnet = sdkFor pkgs; in {
          default = pkgs.mkShell {
            packages = [ dotnet pkgs.fsautocomplete pkgs.fantomas ]
              ++ pkgs.lib.optionals pkgs.stdenv.hostPlatform.isLinux [ pkgs.iproute2 pkgs.procps ];
            DOTNET_ROOT = "${dotnet}/share/dotnet";
            DOTNET_CLI_TELEMETRY_OPTOUT = "1";
            DOTNET_NOLOGO = "1";
            DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1";
            shellHook = ''
              echo "lazyport dev shell · dotnet $(dotnet --version) · run: dotnet run --project src"
            '';
          };
        });

      packages = forAllSystems (pkgs: {
        default = pkgs.buildDotnetModule {
          pname = "lazyport";
          version = "0.1.0";
          src = ./src;
          projectFile = "lazyport.fsproj";
          nugetDeps = ./deps.json;
          dotnet-sdk = sdkFor pkgs;
          dotnet-runtime = pkgs.dotnetCorePackages.runtime_10_0;
          executables = [ "lazyport" ];
          meta.mainProgram = "lazyport";
        };
      });

      apps = forAllSystems (pkgs: {
        default = {
          type = "app";
          program = "${self.packages.${pkgs.stdenv.hostPlatform.system}.default}/bin/lazyport";
        };
      });
    };
}
