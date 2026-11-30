#!/usr/bin/env bash
set -euo pipefail

die() { echo "::error::$*" >&2; exit 1; }
[[ "$TAG" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || die 'Invalid release tag.'
[[ "$COMMIT" =~ ^[0-9a-f]{40}$ ]] || die 'Invalid checked-out commit.'
[[ "$COMMIT" == "$GITHUB_SHA" ]] || die 'Build commit does not match the dispatch commit.'
cd -- "$1"
archive="Hakimi-Windows-${TAG#v}.zip"
base="repos/$GITHUB_REPOSITORY"
marker="Built by windows-release.yml from $COMMIT."
for file in "$archive" SHA256SUMS; do
    [[ -f "$file" && ! -L "$file" ]] || die "Missing artifact $file."
done
mapfile -t lines < SHA256SUMS
[[ ${#lines[@]} == 1 && "${lines[0]}" == "$(sha256sum "$archive")" ]] || die 'ZIP checksum mismatch.'

check_tag() {
    local object type sha
    object=$(gh api "$base/git/ref/tags/$TAG" --jq '.object')
    for _ in {1..8}; do
        type=$(jq -r .type <<<"$object")
        sha=$(jq -r .sha <<<"$object")
        if [[ "$type" == commit ]]; then
            [[ "$sha" == "$COMMIT" ]] || die 'Tag no longer matches the built commit.'
            return
        fi
        [[ "$type" == tag && "$sha" =~ ^[0-9a-f]{40}$ ]] || die 'Unsupported tag object.'
        object=$(gh api "$base/git/tags/$sha" --jq '.object')
    done
    die 'Tag nesting is too deep.'
}

existing=$(gh api --paginate --slurp "$base/releases?per_page=100" |
    jq -c --arg tag "$TAG" '[.[][] | select(.tag_name == $tag)]')
count=$(jq length <<<"$existing")
[[ "$count" == 0 || "$count" == 1 ]] || die 'Multiple releases already refer to this tag.'
if [[ "$count" == 1 ]]; then
    jq -e --arg marker "$marker" '.[0].body == $marker' <<<"$existing" >/dev/null ||
        die 'An existing release belongs to another publisher or commit.'
fi

# A successful exact-ref read or create-only POST is followed by a fresh peeled SHA check.
# This also handles a simultaneous tag creation without ever rewriting the ref.
status=$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $GH_TOKEN" \
    "$GITHUB_API_URL/$base/git/ref/tags/$TAG")
if [[ "$status" == 404 ]]; then
    if ! gh api -X POST "$base/git/refs" -f ref="refs/tags/$TAG" -f sha="$COMMIT" --silent; then
        echo "Checking whether a concurrent publisher created $TAG."
    fi
elif [[ "$status" != 200 ]]; then
    die "Unable to check the existing tag (HTTP $status)."
fi
check_tag
case "$count" in
    0) id=$(gh api -X POST "$base/releases" -f tag_name="$TAG" -f target_commitish="$COMMIT" \
            -f name="$TAG" -f body="$marker" -F draft=true --jq '.id') ;;
    1) id=$(jq -r '.[0].id' <<<"$existing") ;;
    *) die 'Multiple releases already refer to this tag.' ;;
esac
[[ "$id" =~ ^[0-9]+$ ]] || die 'Unexpected release ID.'

get_release() {
    local release
    release=$(gh api "$base/releases/$id")
    jq -e --arg tag "$TAG" --arg marker "$marker" \
        '.tag_name == $tag and .body == $marker' <<<"$release" >/dev/null ||
        die 'An existing release is controlled by another publisher or commit.'
    echo "$release"
}

state=$(get_release)
if [[ $(jq -r .draft <<<"$state") == false ]]; then
    # Recompiling the same commit can give a different PE timestamp. A completed,
    # internally consistent release from this exact commit is an idempotent success.
    jq -e --arg zip "$archive" '([.assets[].name] | sort) == ([$zip,"SHA256SUMS"] | sort) and all(.assets[]; .state == "uploaded")' \
        <<<"$state" >/dev/null || die 'Published release is incomplete; refusing to modify it.'
    zip_id=$(jq -r --arg zip "$archive" '.assets[] | select(.name == $zip) | .id' <<<"$state")
    sum_id=$(jq -r '.assets[] | select(.name == "SHA256SUMS") | .id' <<<"$state")
    digest=$(gh api -H 'Accept: application/octet-stream' "$base/releases/assets/$zip_id" | sha256sum | cut -d' ' -f1)
    published_sum=$(gh api -H 'Accept: application/octet-stream' "$base/releases/assets/$sum_id")
    [[ "$published_sum" == "$digest  $archive" ]] || die 'Existing published checksums do not match.'
    check_tag
    echo "Release $TAG is already published and verified at $COMMIT."
    exit 0
fi

for file in "$archive" SHA256SUMS; do
    state=$(get_release)
    found=$(jq -c --arg name "$file" '[.assets[] | select(.name == $name)]' <<<"$state")
    if [[ $(jq length <<<"$found") == 0 ]]; then
        [[ $(jq -r .draft <<<"$state") == true ]] || die 'Published release is incomplete; refusing to modify it.'
        check_tag
        # Upload to this exact draft ID. An existing filename always conflicts and is never overwritten.
        curl -fsS --request POST \
            -H "Authorization: Bearer $GH_TOKEN" -H 'Content-Type: application/octet-stream' \
            --data-binary "@$file" \
            "https://uploads.github.com/$base/releases/$id/assets?name=$file" >/dev/null
    fi
done

state=$(get_release)
jq -e --arg zip "$archive" '([.assets[].name] | sort) == ([$zip, "SHA256SUMS"] | sort)' \
    <<<"$state" >/dev/null || die 'Unexpected release assets. No existing assets were overwritten.'
for file in "$archive" SHA256SUMS; do
    asset_id=$(jq -er --arg name "$file" '.assets[] | select(.name == $name and .state == "uploaded") | .id' <<<"$state")
    [[ "$asset_id" =~ ^[0-9]+$ ]] || die "Incomplete upload: $file."
    actual=$(gh api -H 'Accept: application/octet-stream' "$base/releases/assets/$asset_id" | sha256sum)
    [[ "${actual%% *}" == "$(sha256sum "$file" | cut -d' ' -f1)" ]] ||
        die "Different existing $file; rerun the failed publish job using its original build artifact."
done
check_tag
if [[ $(jq -r .draft <<<"$state") == true ]]; then
    gh api -X PATCH "$base/releases/$id" -F draft=false --silent
fi
check_tag
echo "Published and verified $GITHUB_REPOSITORY $TAG at $COMMIT."
