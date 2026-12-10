# noren (.NET のアプリ、src/Noren) のイメージ。Native AOT で 1 つの実行ファイルにする。
#
#   docker build -t noren .
#
# 環境変数・ポート・ボリュームの場所・uid は変えない (docs/dotnet-rewrite.md の「変えないもの」)。

# AOT の SDK (clang と リンカが入っている)。AOT は動かす CPU と同じ CPU で組む。CI は amd64 だけ。
# arm64 を出すなら QEMU では AOT のコンパイルがとても遅いので、arm64 のランナーで組む
FROM mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot AS build
WORKDIR /src
COPY global.json Directory.Build.props Noren.slnx ./
COPY src/Noren/Noren.csproj src/Noren/
# 実行イメージの CPU に合う RID だけで restore と publish をする。RID を付けないと SQLite (SQLitePCLRaw) の e_sqlite3 が
# 全 RID 分 (win・osx・ios・android など) runtimes/ に入る
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      amd64|"") echo linux-x64 ;; \
      arm64) echo linux-arm64 ;; \
      *) echo "対応していない TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac > /rid \
 && dotnet restore src/Noren/Noren.csproj -r "$(cat /rid)"
# QR の読み取りに配る zxing-wasm の JS と wasm、画面のスクリプト (Scripts/*.ts) を書き出す TypeScript 7 の tsc を
# npm の tarball から取り、integrity を確かめて obj/ に置く (Noren.csproj の FetchZxingWasm と FetchTypeScript)。
# csproj だけで決まるので、ソースを変えてもこの層は作り直さない。publish は zxing-wasm を出力の zxing/ に入れ、tsc で wwwroot/js/ を作る
RUN dotnet msbuild src/Noren/Noren.csproj "-t:FetchZxingWasm;FetchTypeScript" -nologo -v:q
COPY src/Noren/ src/Noren/
# PublishAot は Noren.csproj。デバッグ情報 (Noren.dbg、50 MB ほど) は出力に置かない (クラッシュダンプを読むときは、
# build の段の src/Noren/bin/Release/net11.0/<RID>/native/Noren.dbg に残るので、docker build --target build で取り出す)。
# SQLite の libe_sqlite3.so は実行ファイルの隣に出る (SQLitePCLRaw はそこから読む)
RUN dotnet publish src/Noren/Noren.csproj -c Release --no-restore -r "$(cat /rid)" -p:CopyOutputSymbolsToPublishDirectory=false -o /out/app
# 配信用のイメージにはシェルが無いので、DB とファイルの置き場もここで作っておく
RUN mkdir -p /out/data /out/files

# 配信用はシェルもパッケージマネージャも無い chiseled。AOT の実行ファイルは .NET の実行環境が要らないので runtime-deps
# (glibc・OpenSSL・CA 証明書・tzdata だけ)。uid 1000:1000 で動かす
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled
WORKDIR /usr/src/app
EXPOSE 3000
ENV PORT=3000
ENV DB_PATH=/usr/src/app/data/noren.db
ENV PRODUCTS_DIR=/usr/src/app/files
COPY --from=build --chown=1000:1000 /out/data ./data
COPY --from=build --chown=1000:1000 /out/files ./files
# アプリは WORKDIR に直に置く (wwwroot と静的ファイルの目録を、起動したところから読む)
COPY --from=build /out/app ./
USER 1000:1000
VOLUME ["/usr/src/app/data", "/usr/src/app/files"]
ENTRYPOINT ["./Noren"]
