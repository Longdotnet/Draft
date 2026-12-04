"""Paired codec benchmark on identical bytes; not a live Zalo acceptance score."""
import argparse
import asyncio
import hashlib
import json
import math
import os
from pathlib import Path
import statistics
import subprocess
import sys
import time


async def evaluate(path):
    from dots_bridge.media_processing import inspect_bytes, media_type, prepare_clip
    source=path.read_bytes()
    mime=media_type(source)
    row={"fixture":path.name,"input_bytes":len(source),"input_sha256":hashlib.sha256(source).hexdigest()}
    started=time.perf_counter()
    try:
        inspection=await inspect_bytes(source,mime,max_frames=3)
        inspected=time.perf_counter()
        row.update(inspect_s=round(inspected-started,3),input_duration_ms=inspection["duration_ms"],
                   input_audio=inspection["has_audio"],input_dimensions=[inspection["width"],inspection["height"]])
        output,meta,thumb=await prepare_clip(source,mime,0,None,"mp4")
        row.update(status="ok",prepare_s=round(time.perf_counter()-inspected,3),
                   output_bytes=len(output),output_duration_ms=meta["duration_ms"],
                   duration_delta_ms=meta["duration_ms"]-inspection["duration_ms"],
                   audio_preserved=meta["has_audio"]==inspection["has_audio"],
                   output_dimensions=[meta["width"],meta["height"]],output_audio_codecs=meta["audio_codecs"],
                   original_bytes=output==source,processing=meta["processing"],thumbnail_bytes=len(thumb))
        row["passed"]=abs(row["duration_delta_ms"])<=350 and row["audio_preserved"] and len(output)<=10*1024*1024
    except Exception as exc:
        row.update(status=getattr(exc,"code",type(exc).__name__),passed=False)
    row["elapsed_s"]=round(time.perf_counter()-started,3)
    return row


def generate(root):
    from dots_bridge.media_processing import binary
    root.mkdir(parents=True,exist_ok=True)
    specs=[
        ("fixture-15.mp4","160x90",12,15,"400k","mp4"),
        ("fixture-56-heavy.mp4","480x270",24,56,"2100k","mp4"),
        ("fixture-90-heavy.mp4","270x480",24,90,"1300k","mp4"),
        ("fixture-90.webm","180x320",15,90,"220k","webm"),
        ("fixture-180.mp4","160x90",12,180,"150k","mp4"),
    ]
    for name,shape,fps,seconds,rate,kind in specs:
        target=root/name
        if target.exists() and target.stat().st_size>0:
            continue
        args=[binary("ffmpeg"),"-v","error","-nostdin","-y","-f","lavfi","-i",
              f"testsrc2=size={shape}:rate={fps}","-f","lavfi","-i","sine=frequency=440:sample_rate=44100",
              "-t",str(seconds),"-threads","1"]
        if kind=="mp4":
            args+=["-c:v","libx264","-preset","veryfast","-pix_fmt","yuv420p",
                   "-b:v",rate,"-minrate",rate,"-maxrate",rate,"-bufsize",str(int(rate[:-1])*2)+"k",
                   "-x264-params","nal-hrd=cbr","-c:a","aac","-b:a","96k","-movflags","+faststart"]
        else:
            args+=["-c:v","libvpx","-deadline","realtime","-cpu-used","5","-b:v",rate,"-c:a","libvorbis"]
        subprocess.run([*args,str(target)],check=True,timeout=180)
        if target.stat().st_size>20*1024*1024:
            raise RuntimeError(f"Fixture exceeds input budget: {target.name}")
    return [root/spec[0] for spec in specs]


def child(path,src):
    env={**os.environ,"PYTHONPATH":str(src.resolve())}
    process=subprocess.run([sys.executable,str(Path(__file__).resolve()),"--single",str(path.resolve())],
                           env=env,capture_output=True,text=True,timeout=160)
    if process.returncode:
        return {"fixture":path.name,"status":"worker_failed","passed":False,"exit_code":process.returncode}
    return json.loads(process.stdout)


def main():
    p=argparse.ArgumentParser()
    p.add_argument("--single",type=Path)
    p.add_argument("--fixture-dir",type=Path)
    p.add_argument("--baseline-src",type=Path)
    p.add_argument("--real-video",type=Path)
    p.add_argument("--output",type=Path)
    p.add_argument("--repeat",type=int,default=1,choices=range(1,6))
    args=p.parse_args()
    if args.single:
        print(json.dumps(asyncio.run(evaluate(args.single))))
        return
    if not all((args.fixture_dir,args.baseline_src,args.output)):
        p.error("fixture-dir, baseline-src and output required")
    paths=generate(args.fixture_dir)
    if args.real_video: paths.append(args.real_video)
    candidate=Path(__file__).resolve().parents[1]/"src"
    rows=[]
    for iteration in range(args.repeat):
        for path in paths:
            order=[("before",args.baseline_src),("after",candidate)]
            if iteration%2: order.reverse()
            for variant,src in order:
                row=child(path,src)
                row.update(variant=variant,iteration=iteration+1)
                rows.append(row)
                print(json.dumps(row,ensure_ascii=True),flush=True)
    summary={}
    for variant in ("before","after"):
        subset=[r for r in rows if r["variant"]==variant]
        elapsed=[r["elapsed_s"] for r in subset if "elapsed_s" in r]
        summary[variant]={"cases":len(subset),"passed":sum(r["passed"] for r in subset),
                          "median_s":round(statistics.median(elapsed),3) if elapsed else None,
                          "p95_s":sorted(elapsed)[math.ceil(.95*len(elapsed))-1] if elapsed else None}
    args.output.write_text(json.dumps({"scope":"local codec only; real media plus synthetic fixtures, no native receipt","summary":summary,"rows":rows},indent=2),encoding="utf-8")
    print(json.dumps(summary),flush=True)


if __name__=="__main__":
    main()
