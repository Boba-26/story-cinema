JOB = {'bootstrap': True}
# Unity provides JOB containing the request ID, visual descriptions and art direction.
import hashlib
import json
import os
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory

from PIL import Image
from huggingface_hub import hf_hub_download


ROOT = Path("/kaggle/working")
INPUT = Path("/kaggle/input")
WIDTH, HEIGHT = 1280, 720
REVISION = "master-1218-1f84309"
RUNTIME_PROFILE = "flux3-klein-base-q6-cuda-v1"
RUNTIME_DIRECTORY = "flux3-runtime"
RENDERER_REPOSITORY = "https://github.com/leejet/stable-diffusion.cpp.git"
WEIGHTS = {
    "--diffusion-model": (
        "leejet/flux-3-image-klein-base-GGUF", "flux3-image-klein-base-Q6_K.gguf"
    ),
    "--llm": (
        "unsloth/Qwen3-VL-4B-Instruct-GGUF", "Qwen3-VL-4B-Instruct-Q4_K_M.gguf"
    ),
    "--vae": (
        "Comfy-Org/Flux-2-Dev", "split_files/vae/flux2-vae.safetensors"
    ),
}


def command(args, stage, *, env=None, timeout=600, stream=False):
    output = None if stream else subprocess.PIPE
    try:
        result = subprocess.run(
            args, env=env, timeout=timeout, text=True, errors="replace",
            stdout=output, stderr=subprocess.STDOUT, check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as error:
        raise RuntimeError(f"{stage}: {error}") from error
    if result.returncode:
        details = f":\n{result.stdout[-3500:]}" if result.stdout else ""
        raise RuntimeError(f"{stage} (exit {result.returncode}){details}")
    return (result.stdout or "").strip()


def find_devices():
    selected = os.getenv("CUDA_VISIBLE_DEVICES")
    if selected is not None and not selected.strip():
        raise RuntimeError("AH_KAGGLE_GPU_MISSING: Kaggle did not assign a CUDA device.")
    if not shutil.which("nvidia-smi"):
        import torch

        visible = selected.split(",") if selected and selected != "all" else None
        devices = [
            (str(index), visible[index].strip() if visible else str(index),
             ".".join(map(str, torch.cuda.get_device_capability(index))))
            for index in range(min(2, torch.cuda.device_count()))
        ]
        if not devices:
            raise RuntimeError("AH_KAGGLE_GPU_MISSING: Kaggle did not assign a CUDA device.")
        return devices
    rows = command(
        ["nvidia-smi", "--query-gpu=index,uuid,compute_cap", "--format=csv,noheader"],
        "Reading the Kaggle GPU allocation",
    )
    available = [tuple(value.strip() for value in row.split(",")) for row in rows.splitlines()]
    if selected and selected != "all":
        visible = selected.split(",")
        available = [
            row for row in available if any(
                item.strip() == row[0] or row[1].startswith(item.strip())
                for item in visible if item.strip()
            )
        ]
    if not available:
        raise RuntimeError("AH_KAGGLE_GPU_MISSING: Kaggle did not assign a CUDA device.")
    return available[:2]


def install_renderer(work, devices):
    source = work / "sd-cpp"
    build = source / "build"
    if not shutil.which("nvcc"):
        cuda = Path("/usr/local/cuda/bin")
        if not (cuda / "nvcc").is_file():
            raise RuntimeError("The Kaggle notebook image does not include the CUDA compiler.")
        os.environ["PATH"] = str(cuda) + os.pathsep + os.environ.get("PATH", "")
    command(
        ["git", "clone", "--depth", "1", "--branch", REVISION, RENDERER_REPOSITORY, str(source)],
        "Downloading stable-diffusion.cpp",
    )
    command(
        ["git", "-C", str(source), "submodule", "update", "--init", "--recursive", "--depth", "1"],
        "Fetching renderer dependencies",
    )
    architectures = ";".join(sorted({row[2].replace(".", "") for row in devices}))
    # Kaggle mounts the versioned NVIDIA driver library without a development symlink.
    # FindCUDAToolkit otherwise omits the CUDA::cuda_driver target.
    drivers = [
        path for directory in (
            Path("/usr/lib/x86_64-linux-gnu"), Path("/usr/local/nvidia/lib64"),
            Path("/usr/local/cuda/targets/x86_64-linux/lib/stubs"), Path("/opt/lib"),
        )
        for name in ("libcuda.so.1", "libcuda.so")
        if (path := directory / name).is_file()
    ]
    if not drivers and shutil.which("ldconfig"):
        libraries = command(["ldconfig", "-p"], "Finding the mounted CUDA driver")
        drivers = [Path(line.rsplit(" => ", 1)[1]) for line in libraries.splitlines()
                   if "libcuda.so.1 " in line and " => " in line]
    if not drivers:
        raise RuntimeError("The Kaggle CUDA driver library could not be located.")
    print(f"Configuring the CUDA renderer for SM {architectures}", flush=True)
    generator = ["-G", "Ninja"] if shutil.which("ninja") else []
    command(
        ["cmake", "-S", str(source), "-B", str(build), *generator, "-DCMAKE_BUILD_TYPE=Release",
         "-DSD_CUDA=ON", "-DSD_CUDA_CUTLASS_PATH:PATH=", "-DSD_WEBP=OFF",
         "-DSD_WEBM=OFF", "-DSD_OPENSSL=OFF", "-DGGML_NATIVE=OFF",
         f"-DCUDA_cuda_driver_LIBRARY={drivers[0]}",
         f"-DCMAKE_CUDA_ARCHITECTURES={architectures}"],
        "Configuring the CUDA renderer", stream=True,
    )
    parallel = str(min(4, len(os.sched_getaffinity(0))))
    print(f"Building the CUDA renderer using {parallel} workers", flush=True)
    command(
        ["cmake", "--build", str(build), "--target", "sd-cli", "--parallel", parallel],
        "Building the CUDA renderer", timeout=5400, stream=True,
    )
    executable = build / "bin" / "sd-cli"
    if not executable.is_file():
        raise RuntimeError("The CUDA build did not produce sd-cli.")
    return executable


def download_weights(work):
    arguments = []
    for option, (repository, name) in WEIGHTS.items():
        print(f"Downloading {name}", flush=True)
        path = hf_hub_download(repository, name, cache_dir=work / "weights", token=False)
        arguments.extend((option, path))
    return arguments


def device_environment(gpu, executable):
    env = os.environ.copy()
    env["CUDA_VISIBLE_DEVICES"] = gpu[1]
    env["OMP_NUM_THREADS"] = "2"
    local_libraries = str(executable.parent / "lib")
    current_libraries = env.get("LD_LIBRARY_PATH")
    env["LD_LIBRARY_PATH"] = os.pathsep.join(filter(None, (local_libraries, current_libraries)))
    return env


def publish_runtime():
    ROOT.mkdir(parents=True, exist_ok=True)
    devices = find_devices()
    with TemporaryDirectory(prefix="alternative-history-bootstrap-", dir=ROOT) as folder:
        work = Path(folder)
        destination = work / RUNTIME_DIRECTORY
        destination.mkdir()
        executable = install_renderer(work, devices)
        binary = destination / "sd-cli"
        shutil.copy2(executable, binary)
        libraries = destination / "lib"
        libraries.mkdir()
        dependencies = command(["ldd", str(executable)], "Inspecting the renderer libraries")
        source = work / "sd-cpp"
        for line in dependencies.splitlines():
            match = re.search(r"^\s*(\S+)\s+=>\s+(/\S+)", line)
            if match:
                target = Path(match.group(2)).resolve()
                if target.is_relative_to(source):
                    shutil.copy2(target, libraries / match.group(1))

        weights = download_weights(work)
        for path in weights[1::2]:
            # Move downloaded blobs instead of allocating another full set of weights.
            file = Path(path)
            os.replace(file.resolve(), destination / file.name)
        files = {
            file.relative_to(destination).as_posix(): file.stat().st_size
            for file in destination.rglob("*") if file.is_file()
        }
        manifest = {
            "profile": RUNTIME_PROFILE,
            "renderer": REVISION,
            "architectures": sorted({row[2] for row in devices}),
            "files": files,
        }
        print("Checking the packaged renderer", flush=True)
        command([str(binary), "--version"], "Checking the packaged CUDA renderer",
                env=device_environment(devices[0], binary))
        (destination / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
        os.replace(destination, ROOT / RUNTIME_DIRECTORY)
    print("Private reusable FLUX.3 runtime is ready", flush=True)


def cached_runtime(runtime, work, devices):
    if not isinstance(runtime, str) or not re.fullmatch(r"[a-z0-9_-]+(?:/[a-z0-9_-]+)?", runtime):
        raise RuntimeError("AH_KAGGLE_RUNTIME_MISSING: The private FLUX.3 runtime source is required.")
    slug = runtime.rsplit("/", 1)[-1]
    matches = [
        path for path in INPUT.rglob(f"{RUNTIME_DIRECTORY}/manifest.json")
        if slug in path.relative_to(INPUT).parts[:-2]
    ]
    if len(matches) != 1:
        raise RuntimeError(f"AH_KAGGLE_RUNTIME_MISSING: Expected one mounted FLUX.3 runtime for {slug}.")
    manifest_path = matches[0]
    directory = manifest_path.parent
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        sizes = manifest["files"]
        if manifest["profile"] != RUNTIME_PROFILE or manifest["renderer"] != REVISION:
            raise ValueError("The cached renderer version does not match.")
        if not {row[2] for row in devices}.issubset(manifest["architectures"]):
            raise ValueError("The cached renderer does not support the assigned GPU architecture.")
        weights = []
        for option, (_, repository_path) in WEIGHTS.items():
            name = Path(repository_path).name
            weights.extend((option, str(checked_file(directory, name, sizes))))
        executable = work / "sd-cli"
        shutil.copy2(checked_file(directory, "sd-cli", sizes), executable)
        executable.chmod(0o700)
        libraries = work / "lib"
        libraries.mkdir()
        for name in sizes:
            if re.fullmatch(r"lib/[A-Za-z0-9_+.-]+\.so(?:\.[0-9.]+)?", name):
                library = checked_file(directory, name, sizes)
                shutil.copy2(library, libraries / library.name)
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise RuntimeError(f"AH_KAGGLE_RUNTIME_INVALID: {error}") from error
    print(f"Using the mounted private FLUX.3 runtime {slug}", flush=True)
    return executable, weights


def checked_file(directory, name, sizes):
    path = directory / name
    if not path.is_file() or path.stat().st_size != sizes[name] or sizes[name] <= 0:
        raise ValueError(f"Missing or incomplete cached file: {name}")
    return path


def render(executable, weights, work, gpu, name, prompt, seed, reference=None):
    width, height = (WIDTH, HEIGHT) if name.startswith("frame-") else (640, 384)
    temporary = work / f"{name}.png"
    arguments = [
        str(executable), *weights, "--cfg-scale", "3.5", "--steps", "24",
        "--sampling-method", "euler", "--threads", "2", "--mmap", "--vae-tiling",
        "-W", str(width), "-H", str(height), "-s", str(seed),
        "-p", prompt, "-o", str(temporary),
    ]
    if reference is not None:
        arguments.extend(("-r", str(reference)))
    print(f"Rendering {name} via GPU {gpu[0]}", flush=True)
    command(arguments, f"Rendering {name}", env=device_environment(gpu, executable), timeout=900)
    with Image.open(temporary) as image:
        if image.format != "PNG" or image.size != (width, height):
            raise RuntimeError(f"{name} has an unexpected format or size.")
        image.load()
        if not any(low != high for low, high in image.convert("RGB").getextrema()):
            raise RuntimeError(f"{name} rendered as a solid color.")
    if name.startswith("frame-"):
        output = ROOT / temporary.name
        os.replace(temporary, output)
        return output
    return temporary


def main(job):
    if job.get("bootstrap") is True:
        publish_runtime()
        return
    job_id = job["id"]
    shots = sorted(job["shots"], key=lambda shot: shot["number"])
    if not re.fullmatch(r"[a-fA-F0-9]{32}", job_id):
        raise ValueError("Invalid request ID.")
    if [shot["number"] for shot in shots] != list(range(1, 16)):
        raise ValueError("Expected 15 ordered frame descriptions.")
    style = job["style"].strip()
    if not style or any(not shot["image"].strip() for shot in shots):
        raise ValueError("Every frame needs a description and shared art direction.")

    ROOT.mkdir(parents=True, exist_ok=True)
    receipt = ROOT / "complete.json"
    devices = find_devices()
    seed = int(hashlib.sha256(job_id.encode("ascii")).hexdigest()[:7], 16)
    with TemporaryDirectory(prefix="alternative-history-", dir=ROOT) as folder:
        work = Path(folder)
        if job.get("allowUncached") is True and not job.get("runtime"):
            print("Preparing the FLUX.3 Image Klein Base CUDA renderer for this test", flush=True)
            executable = install_renderer(work, devices)
            weights = download_weights(work)
        else:
            executable, weights = cached_runtime(job.get("runtime"), work, devices)
        reference = render(
            executable, weights, work, devices[0], "style-study",
            f"An abstract color and brushwork study on paper, without recognizable figures, objects or writing. {style}",
            seed,
        )

        def render_shot(gpu, shot):
            number = shot["number"]
            return render(
                executable, weights, work, gpu, f"frame-{number:02}",
                f"One full-bleed historical narrative illustration. {shot['image']} "
                f"{style} Use the reference for palette, linework, and paper texture only. "
                "Follow the described scene and its composition. No lettering or watermarks.",
                seed + number, reference,
            )

        def render_shots(gpu, assigned):
            failed = []
            for shot in assigned:
                try:
                    render_shot(gpu, shot)
                except RuntimeError as error:
                    print(str(error), flush=True)
                    failed.append(shot)
            return failed

        # One process at a time per card. A failed parallel frame can retry without
        # competing for the host RAM used by the other CUDA process.
        with ThreadPoolExecutor(max_workers=len(devices)) as pool:
            tasks = [
                pool.submit(render_shots, gpu, shots[index::len(devices)])
                for index, gpu in enumerate(devices)
            ]
            failed = [shot for task in tasks for shot in task.result()]
        for shot in failed:
            render_shot(devices[0], shot)

    temporary_receipt = ROOT / "complete.json.tmp"
    temporary_receipt.write_text(
        json.dumps({"id": job_id, "frameCount": len(shots)}), encoding="utf-8"
    )
    os.replace(temporary_receipt, receipt)
    print(f"Complete: {len(shots)} color illustrations", flush=True)


if __name__ == "__main__":
    main(JOB)
