"""Create and read back a new editable Jianying draft without launching its UI."""

import argparse
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory
from uuid import uuid4


def build(root, name, clips, caption):
    import pyJianYingDraft as draft

    if not re.fullmatch(r"[\w-]{1,70}", name) or re.fullmatch(r"CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]", name.upper()):
        raise ValueError("Use a short, safe new draft name.")
    if (root / name).exists():
        raise FileExistsError(root / name)

    material = [draft.VideoMaterial(str(path.resolve(strict=True))) for path in clips]
    if any(item.duration < 2_000_000 for item in material):
        raise ValueError("Each source video must have at least two seconds.")

    with TemporaryDirectory(prefix=".ghoststage-", dir=root) as staging_dir:
        project = draft.DraftFolder(staging_dir).create_draft(name, 1280, 720, 30)
        project.content["id"] = str(uuid4()).upper()
        video_track = project.append_track(draft.TrackSpec(draft.TrackType.video, "GhostStage Clips"))
        for index, item in enumerate(material):
            segment = draft.VideoSegment(item, draft.Timerange(index * 2_000_000, 2_000_000),
                                         source_timerange=draft.Timerange(0, 2_000_000))
            project.add_segment(segment, video_track)
        caption_track = project.append_track(draft.TrackSpec(draft.TrackType.text, "GhostStage Caption"))
        project.add_segment(draft.TextSegment(caption, draft.Timerange(1_000_000, 2_000_000)), caption_track)
        project.save()
        staged = Path(staging_dir) / name
        result = verify(staged / "draft_content.json", clips, caption)
        meta = staged / "draft_meta_info.json"
        metadata = json.loads(meta.read_text(encoding="utf-8"))
        metadata.update(draft_id=str(uuid4()).upper(), draft_name=name, draft_root_path=root.as_posix(),
                        draft_fold_path=(root / name).as_posix(), tm_duration=result["durationUs"])
        meta.write_text(json.dumps(metadata, ensure_ascii=False), encoding="utf-8")
        staged.rename(root / name)
    return {"draft": str(root / name / "draft_content.json"), "draftId": metadata["draft_id"], **result}


def verify(content, clips, caption):
    observed = json.loads(content.read_text(encoding="utf-8"))
    tracks = {track["name"]: track for track in observed["tracks"]}
    video = tracks["GhostStage Clips"]["segments"]
    text = tracks["GhostStage Caption"]["segments"]
    ranges = [segment["target_timerange"] for segment in video]
    videos = {item["id"]: Path(item["path"]).resolve() for item in observed["materials"]["videos"]}
    texts = {item["id"]: json.loads(item["content"])["text"] for item in observed["materials"]["texts"]}
    if (ranges != [{"start": 0, "duration": 2_000_000}, {"start": 2_000_000, "duration": 2_000_000}]
            or [videos[segment["material_id"]] for segment in video] != [path.resolve() for path in clips]
            or len(text) != 1 or text[0]["target_timerange"] != {"start": 1_000_000, "duration": 2_000_000}
            or texts[text[0]["material_id"]] != caption or observed["duration"] != 4_000_000):
        raise RuntimeError("Saved draft did not match the requested timeline.")
    return {"videoSegmentsUs": ranges, "caption": caption,
            "captionRangeUs": text[0]["target_timerange"], "durationUs": observed["duration"]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("name")
    parser.add_argument("clips", nargs=2, type=Path)
    parser.add_argument("--caption", default="GhostStage timeline check")
    args = parser.parse_args()
    print(json.dumps(build(args.root.resolve(strict=True), args.name, args.clips, args.caption)))
