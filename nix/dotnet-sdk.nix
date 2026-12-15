# Microsoft release metadata: https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
# Temporary exact pin for BTCPay 2.5.0. Remove once nixpkgs supplies SDK 10.0.405.
{ buildNetSdk, buildNetRuntime, buildAspNetCore, ... }:
  let
    sources = component: version: hashes: builtins.mapAttrs (rid: hash: {
      url = "https://builds.dotnet.microsoft.com/dotnet/${component}/${version}/${
        if component == "Sdk" then "dotnet-sdk"
        else if component == "Runtime" then "dotnet-runtime"
        else "aspnetcore-runtime"
      }-${version}-${rid}.tar.gz";
      sha512 = hash;
    }) hashes;
    runtime = buildNetRuntime {
      version = "10.0.16";
      srcs = sources "Runtime" "10.0.16" {
        linux-x64 = "b4cd850a1a2e35254220372ee825feca202df3f51d869c14e7b98ea348ee125c3bbc4f6fa41270f73041d3a167cac2010f148aa2e3070c7791eeb75ad706265d";
        linux-arm64 = "b49e0acb2ec8c0c0d47b10d7aaef4d400f3bf621823bf3522e589fa3ffe2afd2728a1b8405ef5bc2df6ff5d04ec77389878bc0c0e351d2fe07bfac6e1b8895c7";
      };
    };
    aspnetcore = buildAspNetCore {
      version = "10.0.16";
      srcs = sources "aspnetcore/Runtime" "10.0.16" {
        linux-x64 = "83b3fb5c730d118e3dfc23b3ec3bc52b3340bf793a73ed16c1e4d15fc8baf85ebe4b4d52f5ca2dc542dda67a55c060bc8911204ba2f3217d4b644b966cf1aa72";
        linux-arm64 = "8f7b6d3350e9c7387fa55dc8deb19c8a797462714d38343f016ef6c388cc78c38bc9fc5dfa5e317f2098dcd968a43dd1792dfdcdf25d29bd1587e6b1fbd3d0f6";
      };
    };
  in {
    sdk = buildNetSdk {
      version = "10.0.405";
      srcs = sources "Sdk" "10.0.405" {
        linux-x64 = "04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5";
        linux-arm64 = "edd11c67120c01ca567547f5eaf018fbff6dad7f3bf09b2528b81f4e52c99aec931be3a486552578b988937ef3fabf7a097e9d9fdc91473c79503ae3cee8d7bb";
      };
      inherit runtime aspnetcore;
      # This plugin is framework-dependent, with no apphost, AOT or cross-RID
      # publishing. Its reference packs are already bundled in the SDK tarball.
      commonPackages = [ ];
      hostPackages = { linux-x64 = [ ]; linux-arm64 = [ ]; };
      targetPackages = { linux-x64 = [ ]; linux-arm64 = [ ]; };
    };
  }
