{
  description = "BTCPay Server Fireblocks plugin development environment and package";

  inputs = {
    # SDK 10.0.405 is pinned separately until nixpkgs supplies it (see nix/dotnet-sdk.nix).
    nixpkgs.url = "github:NixOS/nixpkgs/1c89083e451e891152365b799595cf7790a43325";
    # Keep this revision aligned with the submodules/btcpayserver gitlink (v2.5.0).
    btcpayserver = {
      url = "github:btcpayserver/btcpayserver/95bc38a49989f27b350713f3b170a581c71c7285";
      flake = false;
    };
  };

  outputs = { self, nixpkgs, btcpayserver }:
    let
      systems = [ "x86_64-linux" "aarch64-linux" ];
      forAllSystems = nixpkgs.lib.genAttrs systems;
      pluginName = "BTCPayServer.Plugins.Fireblocks";
      pluginDir = "share/btcpayserver/Plugins/${pluginName}";
    in
    {
      packages = forAllSystems (system:
        let
          pkgs = import nixpkgs { inherit system; };
          plugin = pkgs.buildDotnetModule rec {
            pname = pluginName;
            version = "0.1.6";
            src = self;

            projectFile = "src/${pname}/${pname}.csproj";
            nugetDeps = ./nix/deps.json;
            dotnet-sdk = (pkgs.dotnetCorePackages.buildDotnetSdk ./nix/dotnet-sdk.nix).sdk;
            runtimeId = null;
            useAppHost = false;
            executables = [ ];
            installPath = "${placeholder "out"}/${pluginDir}";

            # Flake sources do not include Git submodule contents. Supply the
            # same pinned host revision at the ProjectReference's expected path.
            postPatch = ''
              mkdir --parents submodules
              rm -rf submodules/btcpayserver
              cp --recursive ${btcpayserver} submodules/btcpayserver
              chmod --recursive u+w submodules/btcpayserver
            '';

            meta = {
              description = "Fireblocks Flow hosted payment links for BTCPay Server";
              homepage = "https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks";
              license = nixpkgs.lib.licenses.mit;
              platforms = nixpkgs.lib.platforms.linux;
            };
          };
        in
        {
          default = plugin;
          fetch-deps = plugin.fetch-deps;
        });

      checks = forAllSystems (system:
        let
          pkgs = import nixpkgs { inherit system; };
          plugin = self.packages.${system}.default;
        in
        {
          package = pkgs.runCommand "fireblocks-package-check" { } ''
            pluginDir=${plugin}/${pluginDir}
            checkFile() {
              if [ ! -s "$pluginDir/$1" ]; then
                echo "Missing or empty plugin package file: $1" >&2
                exit 1
              fi
            }
            checkFile ${pluginName}.dll
            checkFile ${pluginName}.deps.json
            while IFS= read -r content; do
              checkFile "$content"
            done < ${./scripts/required-plugin-content.txt}
            if ! grep -Fq '<Version>${plugin.version}</Version>' ${./src/BTCPayServer.Plugins.Fireblocks/BTCPayServer.Plugins.Fireblocks.csproj}; then
              echo "The Nix package version must match the plugin project version" >&2
              exit 1
            fi
            if find "$pluginDir" -type f -iname 'BTCPayServer*.dll' ! -name '${pluginName}.dll' | grep -q .; then
              echo "The plugin package must not bundle host assemblies" >&2
              exit 1
            fi
            touch "$out"
          '';
        });

      devShells = forAllSystems (system:
        let
          pkgs = import nixpkgs { inherit system; };
        in
        {
          default = pkgs.mkShell {
            packages = [
              (pkgs.dotnetCorePackages.buildDotnetSdk ./nix/dotnet-sdk.nix).sdk
              pkgs.git
              pkgs.python3
              pkgs.postgresql
            ];

            DOTNET_CLI_TELEMETRY_OPTOUT = "1";
            DOTNET_NOLOGO = "1";

            shellHook = ''
              test "$(dotnet --version)" = "10.0.405"
            '';
          };
        });
    };
}
