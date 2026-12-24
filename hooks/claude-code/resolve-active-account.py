import argparse
import json
import sys


def first_non_empty_str(item: dict[str, object], *keys: str) -> str | None:
    for key in keys:
        val = item.get(key)
        if isinstance(val, str) and val:
            return val
    return None


def side_matches(item: dict[str, object], want_side: str, local_side: str) -> bool:
    raw_side = item.get("side")
    item_side = raw_side.lower() if isinstance(raw_side, str) else ""
    if want_side:
        return item_side == want_side
    if local_side and item_side:
        return item_side == local_side
    return True


def resolve_from_active_sides(
    data: dict[str, object], want_side: str, local_side: str
) -> str | None:
    active_sides = data.get("activeSides")
    if not isinstance(active_sides, list):
        return None
    local_mid = data.get("machineId")
    for item in active_sides:
        if not isinstance(item, dict):
            continue
        is_local = (
            item.get("isLocal") is True
            or (local_mid is not None and item.get("machineId") == local_mid)
            or item.get("machineId") == "local"
        )
        if is_local and side_matches(item, want_side, local_side):
            val = first_non_empty_str(item, "account", "email")
            if val is not None:
                return val
    return None


def resolve_from_sides(
    data: dict[str, object], want_side: str, local_side: str
) -> str | None:
    sides = data.get("sides")
    if not isinstance(sides, list):
        return None
    for item in sides:
        if not isinstance(item, dict):
            continue
        is_local = item.get("isLocal") is True or item.get("current") is True
        if is_local and side_matches(item, want_side, local_side):
            val = first_non_empty_str(item, "account", "email")
            if val is not None:
                return val
    return None


def resolve_top_level_account(data: dict[str, object]) -> str | None:
    direct = first_non_empty_str(data, "activeAccount")
    if direct is not None:
        return direct

    live_acct = data.get("liveAccount")
    if isinstance(live_acct, str) and live_acct:
        return live_acct
    if isinstance(live_acct, dict):
        email = first_non_empty_str(live_acct, "email")
        if email is not None:
            return email

    live = data.get("live")
    if isinstance(live, dict):
        return first_non_empty_str(live, "email")
    return None


def resolve_account(data: dict[str, object], target_side: str = "") -> str | None:
    want_side = target_side.strip().lower()
    raw_local_side = data.get("localSide")
    local_side = (
        raw_local_side.strip().lower() if isinstance(raw_local_side, str) else ""
    )

    from_sides = resolve_from_active_sides(
        data, want_side, local_side
    ) or resolve_from_sides(data, want_side, local_side)
    if from_sides is not None:
        return from_sides

    if want_side and local_side != want_side:
        return None

    return resolve_top_level_account(data)


def main() -> int:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--side", default="")
    args, _ = parser.parse_known_args(sys.argv[1:])

    try:
        data = json.loads(sys.stdin.read())
    except (json.JSONDecodeError, ValueError):
        return 0
    if not isinstance(data, dict):
        return 0
    account = resolve_account(data, target_side=args.side)
    if account:
        print(account)
    return 0


if __name__ == "__main__":
    sys.exit(main())
