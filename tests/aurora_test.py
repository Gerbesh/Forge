"""Verify the DLC title and light button at both supported resolutions on an isolated copy."""
import json
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile

ROOT=Path(__file__).resolve().parents[1]
REVIEW=ROOT/'out/review-0.4.0'
# Match Board.TextAt in design coordinates. Measure without wrapping or truncating.
MEASURE=r"""
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$canvas=New-Object System.Drawing.Bitmap 1,1
$g=[System.Drawing.Graphics]::FromImage($canvas)
$g.TextRenderingHint=[System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$title=[System.Drawing.Font]::new('Segoe UI',20,[System.Drawing.FontStyle]::Bold,[System.Drawing.GraphicsUnit]::Pixel)
$light=[System.Drawing.Font]::new('Segoe UI',14,[System.Drawing.FontStyle]::Bold,[System.Drawing.GraphicsUnit]::Pixel)
foreach($lang in @('ru','en')){
    $text=Get-Content -LiteralPath "localization/$lang.json" -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    $w=$g.MeasureString($text.title,$title).Width
    $button=$g.MeasureString(($text.aurora+'   L'),$light).Width
    if($w -gt 160 -or $button -gt 115) {throw "Clipped label in $lang, widths $w and $button"}
    Write-Output "$lang $w $button"
}
$title.Dispose()
$light.Dispose()
$g.Dispose()
$canvas.Dispose()
"""


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    details=json.loads((REVIEW/'editions.json').read_bytes())
    base=Path(details['root']).resolve()
    assert base.parent==ROOT/'.work/channels' and details['rollbackVerified']
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Preview ') as temp:
        game=Path(temp)/'DepotAurora'
        shutil.copytree(base/'packages/aurora/players/DepotAurora',game)
        contract=json.loads((game/'build.json').read_bytes())['contract']
        measured=subprocess.run(['pwsh.exe','-NoProfile','-NonInteractive','-Command',MEASURE],
                       creationflags=subprocess.CREATE_NO_WINDOW,cwd=game,capture_output=True,timeout=30)
        assert measured.returncode==0,measured.stderr.decode('utf-8','replace')
        print(measured.stdout.decode().strip())
        for locale in ('ru','en'):
            def run(*cmd):
                args=[ROOT/'out/cli/forge.exe',*cmd,'--locale',locale,'--project',game,'--session',locale]
                result=subprocess.run(args,capture_output=True,timeout=60,check=True)
                return json.loads(result.stdout)
            run('command','dispatch')
            run('simulate','--ticks','40')
            for width in (1920,2560):
                height=width*9//16
                frame=run('capture','--ui','--width',str(width),'--height',str(height))
                assert frame['tick']==40 and frame['contract']==contract
                assert frame['design']['light']=='aurora' and frame['design']['locale']==locale
                with open(frame['png'],'rb') as f:
                    assert struct.unpack('>II',f.read(24)[16:])==(width,height)
                name=REVIEW/f'aurora-{locale}-{width}.png'
                shutil.copyfile(frame['png'],name)
                print(name.name)


if __name__=='__main__':
    main()
