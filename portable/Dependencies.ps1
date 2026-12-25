# Dependency bootstrap for the downloadable Windows build.
function Get-StoryFile([string]$Uri,[string]$Destination,[string]$Sha256='') {
    $parent=Split-Path -Parent $Destination
    New-Item -ItemType Directory -Force $parent | Out-Null
    $temporary="$Destination.part"
    & curl.exe -fL --retry 3 --connect-timeout 20 --progress-bar -o $temporary $Uri
    if($LASTEXITCODE -ne 0){throw "Не удалось скачать $Uri. Повторите запуск мастера."}
    if($Sha256 -and (Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ine $Sha256){
        Remove-Item -LiteralPath $temporary -Force
        throw "Контрольная сумма скачанного файла не совпала: $Uri."
    }
    Move-Item -LiteralPath $temporary -Destination $Destination -Force
}
function Expand-StoryDependency([string]$Uri,[string]$Name,[string]$Sha256='') {
    $state=Join-Path (Get-Location).Path 'State/downloads'
    $archive=Join-Path $state "$Name.zip"
    if(!(Test-Path -LiteralPath $archive)){Get-StoryFile $Uri $archive $Sha256}
    if($Sha256 -and (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $Sha256){
        Remove-Item -LiteralPath $archive -Force
        throw "Повреждён архив $Name. Запустите мастер повторно."
    }
    $stage=Join-Path $state ($Name+'-'+[Guid]::NewGuid().ToString('N'))
    Expand-Archive -LiteralPath $archive -DestinationPath $stage
    return $stage
}
function Get-StoryKaggleCli {
    $root=(Get-Location).Path
    $included=Join-Path $root 'Tools/Kaggle/kaggle.exe'
    if(Test-Path -LiteralPath $included){return $included}
    return Join-Path $root 'LocalModels/piper-env/Scripts/kaggle.exe'
}
function Initialize-StoryDependencies {
    param([switch]$Generation)
    $root=(Get-Location).Path
    $tools=Join-Path $root 'Tools'
    $pg=Join-Path $tools 'PostgreSQL'
    if(!(Test-Path -LiteralPath "$pg/bin/postgres.exe")){
        Write-Host 'Скачиваем PostgreSQL 17 для библиотеки проектов.'
        $stage=Expand-StoryDependency 'https://get.enterprisedb.com/postgresql/postgresql-17.12-4-windows-x64-binaries.zip' 'postgresql-17.12-4' 'a8cc32b7b87f849fe02f53a07a08f5f3fea1941bd607d347f1454e0502806a08'
        $server=Get-ChildItem -LiteralPath $stage -Recurse -Filter postgres.exe -File | Select-Object -First 1
        if(!$server){throw 'В архиве PostgreSQL отсутствует postgres.exe.'}
        $bundle=$server.Directory.Parent.FullName
        New-Item -ItemType Directory -Force $pg | Out-Null
        foreach($part in 'bin','lib','share'){Copy-Item -LiteralPath (Join-Path $bundle $part) -Destination $pg -Recurse -Force}
    }
    if(!$Generation){return}

    $ffmpeg=Join-Path $tools 'ffmpeg.exe'
    if(!(Test-Path -LiteralPath $ffmpeg)){
        Write-Host 'Скачиваем FFmpeg для экспорта в MP4.'
        $stage=Expand-StoryDependency 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip' 'ffmpeg-essentials'
        $binary=Get-ChildItem -LiteralPath $stage -Recurse -Filter ffmpeg.exe -File | Select-Object -First 1
        if(!$binary){throw 'В архиве FFmpeg отсутствует ffmpeg.exe.'}
        Copy-Item -LiteralPath $binary.FullName -Destination $ffmpeg -Force
    }

    $venv=Join-Path $root 'LocalModels/piper-env'
    $python=Join-Path $venv 'Scripts/python.exe'
    $configured=Join-Path $venv '.dependencies-ready'
    if(!(Test-Path -LiteralPath $configured) -or !(Test-Path -LiteralPath $python) -or !(Test-Path -LiteralPath (Get-StoryKaggleCli))){
        Write-Host 'Устанавливаем отдельное окружение Python для озвучки и Kaggle.'
        $uv=Join-Path $tools 'uv.exe'
        if(!(Test-Path -LiteralPath $uv)){
            $stage=Expand-StoryDependency 'https://github.com/astral-sh/uv/releases/latest/download/uv-x86_64-pc-windows-msvc.zip' 'uv-windows-x64'
            $binary=Get-ChildItem -LiteralPath $stage -Recurse -Filter uv.exe -File | Select-Object -First 1
            if(!$binary){throw 'В архиве отсутствует uv.exe.'}
            Copy-Item -LiteralPath $binary.FullName -Destination $uv -Force
        }
        $env:UV_PYTHON_INSTALL_DIR=Join-Path $root 'State/python'
        $env:UV_CACHE_DIR=Join-Path $root 'State/uv-cache'
        if(!(Test-Path -LiteralPath $python)){
            & $uv venv --python 3.12 --managed-python $venv
            if($LASTEXITCODE -ne 0){throw 'Не удалось создать окружение Python 3.12.'}
        }
        $req=Join-Path $root 'requirements-windows.txt'
        & $uv pip install --python $python -r $req
        if($LASTEXITCODE -ne 0){throw 'Не удалось установить Piper, ONNX Runtime или Kaggle CLI.'}
        & $python -c 'from piper import PiperVoice; import onnxruntime, importlib.util; assert importlib.util.find_spec(''kaggle'')'
        if($LASTEXITCODE -ne 0){throw 'Проверка Python-зависимостей не прошла.'}
        New-Item -ItemType File -Force $configured | Out-Null
    }
    $voice=Join-Path $root 'LocalModels/ru_RU-irina-medium.onnx'
    foreach($suffix in '', '.json'){
        if(!(Test-Path -LiteralPath ($voice+$suffix))){
            Write-Host 'Скачиваем русский голос Ирина для Piper.'
            Get-StoryFile ('https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/irina/medium/ru_RU-irina-medium.onnx'+$suffix) ($voice+$suffix)
        }
    }
}
