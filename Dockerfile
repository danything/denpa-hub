# ---------------------------------------------------------------------------
# denpa-hub。Native AOT で実行ファイルにし、管理画面の静的ファイルと一緒に chiseled に置く。
#
# **arch ごとに、その arch のランナーで組む** (AOT のクロスはリンカの揃え直しが要るので、
# 組む段を `--platform=$BUILDPLATFORM` にはしない)。土台は digest で留める。
# 組む段 (-aot) と実行の段は同じ Ubuntu なので、実行ファイルが求める glibc が実行の段にある。
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot@sha256:547160aa4fcc8db1102b1e06d5765411a8b17ebc889db25da513428ad74b3bb7 AS build
ARG TARGETARCH
# 上流へ送る User-Agent に載せるバージョン (CI がタグの名前を渡す)
ARG VERSION=0.0.0
WORKDIR /build
COPY global.json ./
COPY src/DenpaHub/ src/DenpaHub/
# 管理画面の土台の CSS (Blades) は、npm の配布物から使う部品だけを取る
# renovate: datasource=npm depName=@sveti/blades
ARG BLADES_VERSION=3.1.6
ADD https://registry.npmjs.org/@sveti/blades/-/blades-${BLADES_VERSION}.tgz /tmp/blades.tgz
RUN mkdir -p /tmp/blades /out/licenses/blades && tar xzf /tmp/blades.tgz -C /tmp/blades && cp /tmp/blades/package/LICENSE.md /out/licenses/blades/ && \
    cd /tmp/blades/package/css/layered && \
    cat variables.css layout/document.css utilities.css > /build/src/DenpaHub/wwwroot/admin/blades.css
# 管理画面の移動を読み込み表示なしにする JS
# renovate: datasource=npm depName=htmx.org
ARG HTMX_VERSION=4.0.2
ADD https://registry.npmjs.org/htmx.org/-/htmx.org-${HTMX_VERSION}.tgz /tmp/htmx.tgz
RUN mkdir -p /tmp/htmx /out/licenses/htmx && tar xzf /tmp/htmx.tgz -C /tmp/htmx && cp /tmp/htmx/package/LICENSE /out/licenses/htmx/ && \
    cd /tmp/htmx/package/dist && awk 1 htmx.min.js ext/hx-head.min.js > /build/src/DenpaHub/wwwroot/admin/htmx.js
RUN case "${TARGETARCH:-amd64}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "対応していない arch: ${TARGETARCH}" >&2; exit 1 ;; \
    esac && \
    dotnet publish src/DenpaHub/DenpaHub.csproj -c Release -r "${rid}" -p:Version="${VERSION#v}" -p:CopyOutputSymbolsToPublishDirectory=false -o /out
# 実行ファイルに入るパッケージのライセンス。文を同梱しないものは、下で上流のタグから取る。パッケージのバージョンを上げたら、タグも合わせる (Microsoft のものは .NET と同じ MIT)
RUN cd /root/.nuget/packages && for d in */*/; do \
      p="/out/licenses/${d%%/*}" && mkdir -p "$p" && cp "$d"*.nuspec "$p/" && \
      find "$d" -maxdepth 1 -type f \( -iname 'license*' -o -iname '*notice*' \) -exec cp -t "$p/" {} + || exit 1; \
    done
ADD --chmod=644 --checksum=sha256:df1ead8112405db9f2abd4714c3cb90e4615246da5bb345431ed25c198647492 https://raw.githubusercontent.com/DamianEdwards/RazorSlices/v0.12.2/LICENSE /out/licenses/razorslices/
ADD --chmod=644 --checksum=sha256:cba03f5387b05405e56b688376421acae396136af4b5116738dc6e5160f87ddd https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.19.2/LICENSE.txt /out/licenses/microsoft.identitymodel/
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/LICENSE.TXT /out/licenses/sqlitepclraw/
ADD --chmod=644 --checksum=sha256:5a1ab2f670f86dd2f8d42e40a8459cc278ca6d5225a7e2a5fa3ea0184396a6d9 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/NOTICE.TXT /out/licenses/sqlitepclraw/

# ---------------------------------------------------------------------------
# 実行。chiseled の runtime-deps (glibc・libssl・CA 証明書・libstdc++ を含む。ECDH と AES-GCM は OpenSSL を使う)。
# シェルも apt も無い。root では動かさない (Deployment の runAsUser と同じ 65532)
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90
# 管理画面の静的ファイル (wwwroot) は、動かすディレクトリから探す
WORKDIR /app
# 実行ファイルと、その隣から読む libe_sqlite3.so (Microsoft.Data.Sqlite が組み込みで持つもの)・静的ファイルの目録・wwwroot・licenses
COPY --from=build /out/ ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER 65532:65532
ENTRYPOINT ["/app/denpa-hub"]
