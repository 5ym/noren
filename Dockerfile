# noren (.NET のアプリ、src/Noren) のイメージ。
#
#   docker build -t noren .
#
# 環境変数・ポート・ボリュームの場所・uid は変えない (docs/dotnet-rewrite.md の「変えないもの」)。

FROM mcr.microsoft.com/dotnet/sdk:11.0.101-resolute AS build
WORKDIR /src
COPY global.json Directory.Build.props Noren.slnx ./
COPY src/Noren/Noren.csproj src/Noren/
# 実行イメージの CPU に合う RID だけで restore と publish をする。RID を付けないと SQLite (SQLitePCLRaw) の e_sqlite3 が
# 全 RID 分 (win・osx・ios・android など) runtimes/ に入り、イメージが 50 MB ほど大きくなる。
# フレームワーク依存 (--self-contained false) のまま。apphost は使わない (ENTRYPOINT は dotnet Noren.dll)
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
RUN dotnet publish src/Noren/Noren.csproj -c Release --no-restore -r "$(cat /rid)" --self-contained false -p:UseAppHost=false -o /out/app
# 配信用のイメージにはシェルが無いので、DB とファイルの置き場もここで作っておく
RUN mkdir -p /out/data /out/files

# 配信用はシェルもパッケージマネージャも無い chiseled の ASP.NET Core。uid 1000:1000 で動かす
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled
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
ENTRYPOINT ["dotnet", "Noren.dll"]
