#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TOOLS_PY="${SCRIPT_DIR}/release_tools.py"

normalize_version() {
  local raw trimmed stripped p0 p1 p2 p3 part
  local -a parts
  raw="${1}"
  trimmed="${raw#"${raw%%[![:space:]]*}"}"
  trimmed="${trimmed%"${trimmed##*[![:space:]]}"}"
  stripped="${trimmed#v}"
  if [[ ! "${stripped}" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)(\.([0-9]+))?$ ]]; then
    return 1
  fi

  parts=("${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "${BASH_REMATCH[3]}" "${BASH_REMATCH[5]:-0}")
  for i in 0 1 2 3; do
    part="${parts[i]#"${parts[i]%%[!0]*}"}"
    part="${part:-0}"
    if (( ${#part} > 5 || part > 65534 )); then
      return 1
    fi
    parts[i]="${part}"
  done

  printf '%s.%s.%s.%s\n' "${parts[0]}" "${parts[1]}" "${parts[2]}" "${parts[3]}"
}

compare_versions() {
  local normalized_a normalized_b
  local -a a b
  local i
  if ! normalized_a="$(normalize_version "$1")" || ! normalized_b="$(normalize_version "$2")"; then
    return 1
  fi
  IFS='.' read -r -a a <<< "${normalized_a}"
  IFS='.' read -r -a b <<< "${normalized_b}"
  for i in 0 1 2 3; do
    if (( a[i] < b[i] )); then
      echo -1
      return 0
    elif (( a[i] > b[i] )); then
      echo 1
      return 0
    fi
  done
  echo 0
}

date_version() {
  local year month day
  IFS='-' read -r year month day <<< "$1"
  if [[ -z "${year}" || -z "${month}" || -z "${day}" ]]; then
    echo "::error::Invalid release date '$1'." >&2
    return 1
  fi
  printf '%s.%s\n' "${year}" "$((10#${month} * 100 + 10#${day}))"
}

tag_is_resumable() {
  local tag="$1"
  local tag_commit="$2"
  local tag_parent head_parent

  if [[ "${tag_commit}" == "${GITHUB_SHA}" ]]; then
    return 0
  fi

  # A completed release places the catalog commit on top of GITHUB_SHA;
  # an interrupted run may still have the tag on HEAD^ before moving it.
  tag_parent="$(git rev-parse --verify --quiet "${tag_commit}^" || true)"
  head_parent="$(git rev-parse --verify --quiet HEAD^ || true)"
  if [[ "${tag_parent}" == "${GITHUB_SHA}" &&
        "$(git log -1 --format=%s "${tag_commit}")" == "chore(release): ${tag}" ]] &&
     git diff --quiet "${GITHUB_SHA}" "${tag_commit}" -- . \
        ':(exclude)pluginmaster.json' ":(exclude)${CSPROJ_PATH}" ":(exclude)${CHANGELOG_PATH}" ":(exclude)${CHANGELOG_ZH_PATH}"; then
    return 0
  fi
  if [[ "${tag_commit}" == "${head_parent}" &&
        "$(git log -1 --format=%s)" == "chore(release): ${tag}" ]] &&
     git diff --quiet "${tag_commit}" HEAD -- . \
        ':(exclude)pluginmaster.json' ":(exclude)${CSPROJ_PATH}" ":(exclude)${CHANGELOG_PATH}" ":(exclude)${CHANGELOG_ZH_PATH}"; then
    return 0
  fi
  return 1
}

prepare_version() {
  if [[ "${GITHUB_REF}" != "refs/heads/master" ]]; then
    echo "::error::Release workflow must be run from the 'master' branch (got '${GITHUB_REF}')."
    exit 1
  fi

  local release_date day_version current_version current_year current_day current_seq previous_tag sequence
  local version tag tag_commit="" published_raw published_version="" cmp

  release_date="$(TZ=Asia/Shanghai date +%Y-%m-%d)"
  day_version="$(date_version "${release_date}")"

  current_version="$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' "${CSPROJ_PATH}")"
  current_version="${current_version//[[:space:]]/}"
  if ! normalize_version "${current_version}" >/dev/null; then
    echo "::error::Current <Version> '${current_version}' in ${CSPROJ_PATH} is not a valid numeric version."
    exit 1
  fi

  IFS='.' read -r current_year current_day current_seq _ <<< "$(normalize_version "${current_version}")"
  previous_tag="$(git tag --list "v${current_version}")"

  sequence=0
  if [[ -n "${previous_tag}" && "${current_year}.${current_day}" == "${day_version}" ]]; then
    sequence=$((10#${current_seq} + 1))
  fi

  version="${day_version}.${sequence}"
  tag="v${version}"
  while tag_commit="$(git rev-parse --verify --quiet "refs/tags/${tag}^{commit}")"; do
    if tag_is_resumable "${tag}" "${tag_commit}"; then
      break
    fi
    sequence=$((sequence + 1))
    version="${day_version}.${sequence}"
    tag="v${version}"
  done
  echo "Resolved date version ${version} (${release_date}, Asia/Shanghai) from current version ${current_version}."

  if [[ -f pluginmaster.json ]]; then
    published_raw="$(python3 -c 'import json, sys
data = json.load(open(sys.argv[1], encoding="utf-8"))
for item in data:
    if item.get("InternalName") == "vnavmesh":
        print(item.get("AssemblyVersion", ""))
        break
' pluginmaster.json)"
    if [[ -n "${published_raw}" ]]; then
      if ! normalize_version "${published_raw}" >/dev/null; then
        echo "::error::Published AssemblyVersion '${published_raw}' in pluginmaster.json is invalid."
        exit 1
      fi
      published_version="${published_raw}"
    fi
  fi

  if [[ -n "${tag_commit}" ]]; then
    if [[ -n "${published_version}" ]]; then
      cmp="$(compare_versions "${version}" "${published_version}")"
      if (( cmp < 0 )); then
        echo "::error::Cannot resume '${tag}' because it is older than the published catalog version '${published_version}'."
        exit 1
      fi
    fi
  else
    if [[ -n "${published_version}" ]]; then
      cmp="$(compare_versions "${version}" "${published_version}")"
      if (( cmp <= 0 )); then
        echo "::error::New date version '${version}' must be greater than the published catalog version '${published_version}'."
        exit 1
      fi
    fi
    git tag "${tag}" "${GITHUB_SHA}"
    git push origin "refs/tags/${tag}"
  fi

  echo "tag=${tag}" >> "${GITHUB_OUTPUT}"
  echo "version=${version}" >> "${GITHUB_OUTPUT}"
  echo "release_date=${release_date}" >> "${GITHUB_OUTPUT}"
}

check_release_asset() {
  local assets_json="$1"
  local asset_name="$2"
  local asset asset_state asset_id

  asset="$(jq -c --arg name "${asset_name}" '.[] | select(.name == $name)' <<< "${assets_json}" | head -n1)"
  asset_state="$(jq -r '.state // empty' <<< "${asset}")"
  case "${asset_state}" in
    uploaded)
      echo "false"
      ;;
    starter)
      # GitHub can leave an empty placeholder after an interrupted upload.
      asset_id="$(jq -er '.id' <<< "${asset}")"
      gh api --method DELETE "repos/${GITHUB_REPOSITORY}/releases/assets/${asset_id}" >/dev/null
      echo "true"
      ;;
    '')
      echo "true"
      ;;
    *)
      echo "::error::Unexpected state of ${asset_name}: ${asset_state}." >&2
      return 1
      ;;
  esac
}

prepare_release() {
  local release release_id assets_json upload_latest upload_update
  if ! release="$(gh release view "${TAG}" --json databaseId,isDraft)"; then
    gh release create "${TAG}" --title "${TAG}" --draft --verify-tag --generate-notes
    release="$(gh release view "${TAG}" --json databaseId,isDraft)"
  fi

  release_id="$(jq -er '.databaseId' <<< "${release}")"
  assets_json="$(gh api --paginate "repos/${GITHUB_REPOSITORY}/releases/${release_id}/assets" | jq -s 'add // []')"
  upload_latest="$(check_release_asset "${assets_json}" "latest.zip")"
  upload_update="$(check_release_asset "${assets_json}" "update.zip")"

  echo "upload_latest=${upload_latest}" >> "${GITHUB_OUTPUT}"
  echo "upload_update=${upload_update}" >> "${GITHUB_OUTPUT}"
  echo "draft=$(jq -r '.isDraft' <<< "${release}")" >> "${GITHUB_OUTPUT}"
}

download_dalamud() {
  local dalamud_dir download_url
  dalamud_dir="${RUNNER_TEMP}/dalamud"
  mkdir -p "${dalamud_dir}"
  download_url="$(curl -fsSL 'https://kamori.goats.dev/Dalamud/Release/VersionInfo?track=release' | jq -r '.downloadUrl')"
  if [[ -z "${download_url}" || "${download_url}" == "null" ]]; then
    echo "::error::Failed to resolve Dalamud downloadUrl from VersionInfo."
    exit 1
  fi
  curl -fsSL "${download_url}" -o "${RUNNER_TEMP}/dalamud.zip"
  unzip -q "${RUNNER_TEMP}/dalamud.zip" -d "${dalamud_dir}"
  test -f "${dalamud_dir}/Dalamud.dll"
  echo "DALAMUD_HOME=${dalamud_dir}" >> "${GITHUB_ENV}"
}

build_release() {
  dotnet restore ./vnavmesh.sln --locked-mode
  dotnet build "${CSPROJ_PATH}" --no-restore -c Release -p:ContinuousIntegrationBuild=true
  python3 "${TOOLS_PY}" inject-manifest "${ZIP_PATH}" "${CHANGELOG_PATH}" "${TAG}" --changelog-zh "${CHANGELOG_ZH_PATH}" --manifest-name vnavmesh.json
  unzip -tq "${ZIP_PATH}"
}

publish_release() {
  local update_zip="${RUNNER_TEMP}/update.zip"
  if [[ "${UPLOAD_LATEST}" == "true" ]]; then
    gh release upload "${TAG}" "${ZIP_PATH}"
    cp "${ZIP_PATH}" "${update_zip}"
    gh release upload --clobber "${TAG}" "${update_zip}"
  elif [[ "${UPLOAD_UPDATE}" == "true" ]]; then
    gh release download "${TAG}" -p latest.zip -O "${update_zip}"
    gh release upload "${TAG}" "${update_zip}"
  fi

  local current_notes updated_notes status
  current_notes="${RUNNER_TEMP}/current-release-notes.md"
  updated_notes="${RUNNER_TEMP}/updated-release-notes.md"
  gh release view "${TAG}" --json body --jq '.body' > "${current_notes}"
  if python3 "${TOOLS_PY}" merge-release-notes "${CHANGELOG_PATH}" "${CHANGELOG_ZH_PATH}" "${TAG}" "${current_notes}" "${updated_notes}"; then
    gh release edit "${TAG}" --notes-file "${updated_notes}" --verify-tag
  else
    status=$?
    if [[ "${status}" -ne 10 ]]; then
      exit "${status}"
    fi
  fi

  if [[ "${IS_DRAFT}" == "true" ]]; then
    gh release edit "${TAG}" --draft=false --verify-tag
  fi
}

point_tag_to() {
  local target_commit="$1"
  git tag -f "${TAG}" "${target_commit}"
  git push --force origin "refs/tags/${TAG}"
  gh release edit "${TAG}" --target "${target_commit}" --verify-tag
}

finalize_release() {
  local icon_url install_url update_url published_zip published_update_zip published_manifest catalog published_at last_update download_count main_commit release_date release_commit
  icon_url="https://raw.githubusercontent.com/${GITHUB_REPOSITORY}/master/icon.png"
  install_url="https://github.com/${GITHUB_REPOSITORY}/releases/download/${TAG}/latest.zip"
  update_url="https://github.com/${GITHUB_REPOSITORY}/releases/download/${TAG}/update.zip"
  published_zip="${RUNNER_TEMP}/published-latest.zip"
  published_update_zip="${RUNNER_TEMP}/published-update.zip"
  published_manifest="${RUNNER_TEMP}/vnavmesh.json"
  catalog="${RUNNER_TEMP}/pluginmaster.json"

  download_count="$(gh api --paginate "repos/${GITHUB_REPOSITORY}/releases" | jq -s '[.[][] | select(.draft | not) | .assets[] | select(.name | endswith(".zip")) | .download_count] | add // 0')"

  curl -fsSL --retry 5 --retry-all-errors --retry-max-time 90 --max-time 90 \
    "${install_url}" -o "${published_zip}"
  curl -fsSL --retry 5 --retry-all-errors --retry-max-time 90 --max-time 90 \
    "${update_url}" -o "${published_update_zip}"
  cmp "${published_zip}" "${published_update_zip}"
  if [[ "${UPLOAD_LATEST}" == "true" ]]; then
    cmp "${ZIP_PATH}" "${published_zip}"
  fi
  unzip -tq "${published_zip}"
  unzip -Z1 "${published_zip}" | grep -Fx 'vnavmesh.dll' >/dev/null
  unzip -p "${published_zip}" vnavmesh.json > "${published_manifest}"
  jq -e --arg version "${VERSION}" '
    def assembly_version: split(".") | map(tonumber) | if length == 3 then . + [0] else . end;
    .InternalName == "vnavmesh" and
    (.AssemblyVersion | assembly_version) == ($version | assembly_version)
  ' "${published_manifest}" >/dev/null

  published_at="$(gh release view "${TAG}" --json publishedAt --jq '.publishedAt')"
  last_update="$(date -d "${published_at}" +%s)"
  jq --arg icon "${icon_url}" \
     --arg dl_install "${install_url}" \
     --arg dl_update "${update_url}" \
     --argjson downloads "${download_count}" \
     --argjson updated "${last_update}" \
     '[. + {
       IconUrl: $icon,
       DownloadCount: $downloads,
       DownloadLinkInstall: $dl_install,
       DownloadLinkUpdate: $dl_update,
       DownloadLinkTesting: $dl_install,
       LastUpdate: $updated
     }]' \
     "${published_manifest}" > "${catalog}"

  git fetch origin refs/heads/master
  main_commit="$(git rev-parse FETCH_HEAD)"
  if cmp -s <(git show "${main_commit}:pluginmaster.json" | jq -S 'map(del(.DownloadCount))') <(jq -S 'map(del(.DownloadCount))' "${catalog}"); then
    if [[ "$(git log -1 --format=%s "${main_commit}")" == "chore(release): ${TAG}" &&
          "$(git rev-parse --verify --quiet "refs/tags/${TAG}^{commit}" || true)" != "${main_commit}" ]]; then
      point_tag_to "${main_commit}"
    fi
    echo "The public catalog already points to the verified release."
    exit 0
  fi
  if [[ "${main_commit}" != "${GITHUB_SHA}" ]]; then
    echo "::error::Master advanced since this release started. The verified ZIP is published; the catalog was not changed."
    exit 1
  fi

  git config user.name "github-actions[bot]"
  git config user.email "41898282+github-actions[bot]@users.noreply.github.com"

  release_date="${RELEASE_DATE:-$(TZ=Asia/Shanghai date -d "${published_at}" +%Y-%m-%d)}"
  python3 "${TOOLS_PY}" roll-changelogs "${TAG}" "${release_date}" "https://github.com/${GITHUB_REPOSITORY}" "${CHANGELOG_PATH}" "${CHANGELOG_ZH_PATH}"

  cp "${catalog}" pluginmaster.json
  git add "${CSPROJ_PATH}" "${CHANGELOG_PATH}" "${CHANGELOG_ZH_PATH}" pluginmaster.json
  git commit -m "chore(release): ${TAG}"
  release_commit="$(git rev-parse HEAD)"
  git push origin HEAD:refs/heads/master
  point_tag_to "${release_commit}"
}

case "${1:-}" in
  prepare-version) prepare_version ;;
  prepare-release) prepare_release ;;
  download-dalamud) download_dalamud ;;
  build-release) build_release ;;
  publish-release) publish_release ;;
  finalize-release) finalize_release ;;
  *)
    echo "Usage: $0 {prepare-version|prepare-release|download-dalamud|build-release|publish-release|finalize-release}" >&2
    exit 2
    ;;
esac
