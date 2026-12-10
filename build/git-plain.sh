# SPDX-License-Identifier: GPL-3.0-or-later
#
# Sourced by build/fetch-upstream.sh, build/check-upstream.sh, build/build-appimage.sh and build/check-appimage.sh: git
# as the builds use it, without the settings of the machine or of the user, and a way to tell what a folder holds that
# does not go by the clone's own settings either.

# Git reads none of the machine's or the user's settings from here on: not the system's or the user's configuration
# (GIT_CONFIG_NOSYSTEM, GIT_CONFIG_GLOBAL), and not the user's ignore and attributes files (~/.config/git/ignore and
# ~/.config/git/attributes, which git reads even with no configuration: an ignore file hides an added file from a
# check, an attributes file changes line ends as files are checked out). Given as settings of the command line, so
# they also come before a clone's own. Replaced objects (git replace) are not followed: a commit is what its ID says.
plain_git() {
    export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_NO_REPLACE_OBJECTS=1
    export GIT_CONFIG_COUNT=2
    export GIT_CONFIG_KEY_0=core.excludesFile GIT_CONFIG_VALUE_0=/dev/null
    export GIT_CONFIG_KEY_1=core.attributesFile GIT_CONFIG_VALUE_1=/dev/null
}

# Sets up, in the empty folder $2, a repository to compare the checkout at $1 with: one of its own, new, so that
# nothing of the checkout's own repository but its objects is read. Not its configuration (core.autocrlf, core.fileMode,
# status.showUntrackedFiles), not its index (a file marked skip-worktree or assume-unchanged counts as it is on disk),
# not its .git/info/exclude or .git/info/attributes. The objects made go to the new repository: the checkout's own is
# only read (in the builder it is read-only).
compare_setup() {
    compare_checkout=$1 compare_scratch=$2
    git -c init.defaultBranch=main init --quiet --template= "$compare_scratch/repo"
}

# Git on the checkout, through the repository compare_setup made, with the index file $1.
compare_git() {
    local index=$1
    shift
    GIT_DIR="$compare_scratch/repo/.git" GIT_WORK_TREE="$compare_checkout" GIT_INDEX_FILE="$compare_scratch/$index" \
        GIT_ALTERNATE_OBJECT_DIRECTORIES="$compare_checkout/.git/objects" GIT_OPTIONAL_LOCKS=0 \
        git -C "$compare_checkout" "$@"
}

# Prints the tree the checkout holds now: every file of the commit $1 as it is on disk (each read and hashed again,
# none taken as unchanged from what an index says), and every other file there that the checkout's own .gitignore
# files do not ignore.
compare_tree() {
    # (Chained: in a command substitution a failing command would not stop the function.)
    compare_git actual read-tree "$1" && compare_git actual add --all && compare_git actual write-tree
}

# Stops (returns 1, with the files named) if the checkout holds a .gitignore that is not the commit's and hides
# itself: a file named in it, and the .gitignore with it, would be left out of compare_tree, and the build would
# take both. (One inside a folder that is ignored anyway, a build output, changes nothing and is let be.)
compare_no_hidden_ignore() {
    local path found=0 listed=0
    while IFS= read -r -d '' path; do
        # (The last entry is the listing's own: without it git failed, and nothing was looked at.)
        if [ "$path" = "//listed" ]; then
            listed=1
        elif ! compare_git actual check-ignore --quiet --no-index -- "$(dirname "$path")"; then
            echo "error: $compare_checkout/$path is not part of the commit, and hides files from the check; remove it" >&2
            found=1
        fi
    done < <(compare_git actual ls-files -z --others --ignored --exclude-standard -- ':(glob)**/.gitignore' && printf '//listed\0')
    [ "$listed" = 1 ] || { echo "error: could not list the ignored files of $compare_checkout" >&2; return 1; }
    return "$found"
}
