#!/usr/bin/env bash

set -euo pipefail

repo_root="$(git rev-parse --show-toplevel)"
aspire_cli="${ASPIRE_CLI:-aspire}"

cd "$repo_root"

# Optional arguments limit validation to those directories (for example "samples/golang-api").
roots=("${@:-samples}")
apphost_specs=()
for root in "${roots[@]}"; do
    apphost_specs+=(":(glob)${root%/}/**/apphost.go")
done

mapfile -t apphosts < <(git ls-files "${apphost_specs[@]}" | sort)

# Moving or renaming the AppHost must not turn this validation into a silent pass.
if (( ${#apphosts[@]} == 0 )); then
    echo "::error::No Go AppHosts found under ${roots[*]}"
    exit 1
fi

for apphost in "${apphosts[@]}"; do
    sample_dir="$(dirname "$apphost")"
    # "./..." stops at nested modules, such as an API next to the AppHost, so each one is built and
    # vetted from its own directory.
    mapfile -t nested_modules < <(git -C "$sample_dir" ls-files ':(glob)*/**/go.mod' | sort)
    echo "::group::Validate Go AppHost $sample_dir"
    # errexit is ignored inside an if condition, so the commands are chained with && to stop at
    # the first failure. "go build" writes the AppHost binary into the sample directory unless
    # its output is discarded.
    if (
        cd "$sample_dir" &&
        "$aspire_cli" restore --apphost . --non-interactive --nologo &&
        go build -o /dev/null ./... &&
        go vet ./... &&
        for module in "${nested_modules[@]}"; do
            (cd "$(dirname "$module")" && go build -o /dev/null ./... && go vet ./...) || exit
        done
    ); then
        echo "::endgroup::"
    else
        exit_code=$?
        echo "::endgroup::"
        echo "::error file=$apphost::Go AppHost validation failed for $sample_dir"
        exit "$exit_code"
    fi
done

echo "Validated ${#apphosts[@]} Go AppHosts."
