import contextlib
import dataclasses
import datetime
import json
import os
import pathlib
import sys


@dataclasses.dataclass(frozen=True)
class CheckpointUpdate:
    checkpoint: pathlib.Path
    event: str
    session_id: str
    agent_id: str
    agent_type: str
    transcript_path: str


def load_json_dict(raw: str) -> dict[str, object] | None:
    try:
        data = json.loads(raw)
    except (json.JSONDecodeError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def load_json_file(path: pathlib.Path) -> dict[str, object] | None:
    try:
        with path.open(encoding="utf-8") as fh:
            data = json.load(fh)
    except (OSError, json.JSONDecodeError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def parse_checkpoint(raw: str) -> int:
    data = load_json_dict(raw)
    if data is None:
        return 0
    event = str(data.get("hook_event_name") or "")
    session_id = str(data.get("session_id") or "")
    agent_id = str(data.get("agent_id") or "")
    agent_type = str(data.get("agent_type") or "unknown")
    transcript_path = str(data.get("agent_transcript_path") or "")
    print(f"{event}\t{session_id}\t{agent_id}\t{agent_type}\t{transcript_path}")
    return 0


def parse_stop_failure(raw: str) -> int:
    data = load_json_dict(raw)
    if data is None:
        return 0
    sid = str(data.get("session_id") or "")
    err = str(data.get("error_type") or data.get("error") or "unknown")
    print(f"{sid}\t{err}")
    return 0


def parse_resume(raw: str) -> int:
    data = load_json_dict(raw)
    if data is None:
        return 0
    source = str(data.get("source") or "")
    sid = str(data.get("session_id") or "")
    print(f"{source}\t{sid}")
    return 0


def write_atomic(checkpoint: pathlib.Path, doc: dict[str, object]) -> None:
    tmp_file = checkpoint.parent / f".{checkpoint.name}.tmp.{os.getpid()}"
    with tmp_file.open("w", encoding="utf-8") as fh:
        json.dump(doc, fh, separators=(",", ":"))
    tmp_file.replace(checkpoint)


def update_checkpoint(req: CheckpointUpdate) -> int:
    if req.event == "SubagentStart":
        now = datetime.datetime.now(datetime.UTC).strftime("%Y-%m-%dT%H:%M:%SZ")
        doc: dict[str, object] = {
            "session_id": req.session_id,
            "interrupted": False,
            "error_type": None,
            "interrupted_at": None,
            "active_subagents": [],
        }
        if req.checkpoint.is_file():
            loaded = load_json_file(req.checkpoint)
            if loaded is not None:
                doc.update(loaded)
        raw_subs = doc.get("active_subagents")
        existing = [
            item
            for item in (raw_subs if isinstance(raw_subs, list) else [])
            if isinstance(item, dict) and item.get("agent_id") != req.agent_id
        ]
        existing.append(
            {
                "agent_id": req.agent_id,
                "agent_type": req.agent_type,
                "started_at": now,
                "agent_transcript_path": req.transcript_path,
            }
        )
        doc["session_id"] = req.session_id
        doc["active_subagents"] = existing
        write_atomic(req.checkpoint, doc)
    elif req.event == "SubagentStop":
        if not req.checkpoint.is_file():
            return 0
        loaded = load_json_file(req.checkpoint)
        if loaded is None:
            return 0
        raw_subs = loaded.get("active_subagents")
        remaining = [
            item
            for item in (raw_subs if isinstance(raw_subs, list) else [])
            if isinstance(item, dict) and item.get("agent_id") != req.agent_id
        ]
        if not remaining:
            with contextlib.suppress(OSError):
                req.checkpoint.unlink()
        else:
            loaded["active_subagents"] = remaining
            write_atomic(req.checkpoint, loaded)
    return 0


def mark_interrupted(checkpoint: pathlib.Path, error_type: str, now: str) -> int:
    if not checkpoint.is_file():
        print(0)
        return 0
    doc = load_json_file(checkpoint)
    if doc is None:
        print(0)
        return 0
    subs = doc.get("active_subagents")
    if not isinstance(subs, list) or not subs:
        print(0)
        return 0
    doc["interrupted"] = True
    doc["error_type"] = error_type
    doc["interrupted_at"] = now
    for item in subs:
        if isinstance(item, dict):
            item["interrupted"] = True
            item["error_type"] = error_type
            item["interrupted_at"] = now
    write_atomic(checkpoint, doc)
    print(len(subs))
    return 0


def build_stop_failure_body(sid: str, err: str, now: str, count_str: str) -> int:
    print(
        json.dumps(
            {
                "event": "stop_failure",
                "session_id": sid,
                "error_type": err,
                "timestamp": now,
                "interrupted_subagents": int(count_str),
            },
            separators=(",", ":"),
        )
    )
    return 0


def format_line(item: dict[str, object]) -> str:
    aid = str(item.get("agent_id") or "unknown")
    atype = str(item.get("agent_type") or "unknown")
    tp = str(item.get("agent_transcript_path") or "")
    suffix = f" transcript={tp}" if tp else ""
    return f"- {aid} ({atype}){suffix}"


def recover_resume(checkpoint: pathlib.Path) -> int:
    if not checkpoint.is_file():
        return 0
    doc = load_json_file(checkpoint)
    if doc is None:
        return 0
    subs = doc.get("active_subagents")
    if doc.get("interrupted") is not True or not isinstance(subs, list) or not subs:
        return 0

    error_type = str(doc.get("error_type") or "stop_failure")
    interrupted_at = str(doc.get("interrupted_at") or "unknown")
    with contextlib.suppress(OSError):
        checkpoint.unlink()

    count = len(subs)
    if count == 1:
        print(
            f"[ccar-recovery] Previous turn stopped ({error_type} at {interrupted_at}); "
            "1 interrupted subagent:"
        )
        print(format_line(subs[0]))
        print(
            "Verify partial results or re-run the interrupted subagent before continuing."
        )
    elif count == 2:
        print(
            f"[ccar-recovery] Previous turn stopped ({error_type} at {interrupted_at}); "
            "2 interrupted subagents:"
        )
        print(format_line(subs[0]))
        print(format_line(subs[1]))
        print(
            "Verify partial results or re-run interrupted subagents before continuing."
        )
    else:
        extra = []
        for item in subs[2:]:
            if not isinstance(item, dict):
                continue
            aid = str(item.get("agent_id") or "unknown")
            atype = str(item.get("agent_type") or "unknown")
            tp = str(item.get("agent_transcript_path") or "")
            extra.append(f"{aid}({atype}):{tp}" if tp else f"{aid}({atype})")
        extra_str = ", ".join(extra)
        print(
            f"[ccar-recovery] Previous turn stopped ({error_type} at {interrupted_at}); "
            f"{count} interrupted subagents:"
        )
        print(format_line(subs[0]))
        print(f"{format_line(subs[1])} (+{count - 2} more: {extra_str})")
        print(
            "Verify partial results or re-run interrupted subagents before continuing."
        )
    return 0


def main() -> int:
    if len(sys.argv) < 2:
        return 0
    cmd = sys.argv[1]
    if cmd == "parse-checkpoint":
        return parse_checkpoint(sys.stdin.read())
    if cmd == "parse-stop-failure":
        return parse_stop_failure(sys.stdin.read())
    if cmd == "parse-resume":
        return parse_resume(sys.stdin.read())
    if cmd == "update-checkpoint" and len(sys.argv) >= 8:
        req = CheckpointUpdate(
            checkpoint=pathlib.Path(sys.argv[2]),
            event=sys.argv[3],
            session_id=sys.argv[4],
            agent_id=sys.argv[5],
            agent_type=sys.argv[6],
            transcript_path=sys.argv[7],
        )
        return update_checkpoint(req)
    if cmd == "mark-interrupted" and len(sys.argv) >= 5:
        return mark_interrupted(pathlib.Path(sys.argv[2]), sys.argv[3], sys.argv[4])
    if cmd == "stop-failure-body" and len(sys.argv) >= 6:
        return build_stop_failure_body(
            sys.argv[2], sys.argv[3], sys.argv[4], sys.argv[5]
        )
    if cmd == "recover-resume" and len(sys.argv) >= 3:
        return recover_resume(pathlib.Path(sys.argv[2]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
