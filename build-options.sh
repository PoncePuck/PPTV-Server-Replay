#!/usr/bin/env sh
# Read the configuration for all builds, checks and package copies.
# Reject other options so they cannot change the output path or enable deployment.
configuration=Debug
while [ "$#" -gt 0 ]; do
    case "$1" in
        -c|--configuration)
            if [ "$#" -lt 2 ]; then
                echo "Missing build configuration." >&2
                exit 2
            fi
            configuration=$2
            shift 2
            ;;
        --configuration=*|-p:Configuration=*|/p:Configuration=*)
            configuration=${1#*=}
            shift
            ;;
        *)
            echo "Unsupported build option: $1. Use -c Debug or -c Release." >&2
            exit 2
            ;;
    esac
done
case "$configuration" in
    Debug|Release) ;;
    *) echo "Unsupported build configuration: $configuration." >&2; exit 2 ;;
esac
