"""Draws the ACMail logo and writes the pictures and the icon. Needs Pillow and Microsoft Edge.

The large sizes carry the name. At 64 pixels and below it would be a smudge, so the
envelope is drawn bigger instead.
"""
import pathlib
import subprocess
import sys
import tempfile

from PIL import Image

HERE = pathlib.Path(__file__).resolve().parent
ICON = HERE.parent / "src" / "ACMail.App" / "ACMail.ico"
EDGE = r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"


def svg(named: bool) -> str:
    # One envelope, placed higher when the name sits under it and larger when it doesn't.
    place = "translate(512 408)" if named else "translate(512 512) scale(1.36)"
    name = (
        '<text x="528" y="752" text-anchor="middle" font-family="Cascadia Mono, Consolas, monospace" font-weight="700" '
        'font-size="88" letter-spacing="32" fill="#3bf07a" filter="url(#glow)">ACMail</text>' if named else ""
    )
    return f"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1024 1024" width="1024" height="1024">
<defs>
<radialGradient id="tile" cx=".5" cy="0" r="1"><stop offset="0" stop-color="#0c190f"/><stop offset="1" stop-color="#050a06"/></radialGradient>
<filter id="glow" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation="20" result="b"/><feComponentTransfer in="b" result="s"><feFuncA type="linear" slope=".55"/></feComponentTransfer><feMerge><feMergeNode in="s"/><feMergeNode in="SourceGraphic"/></feMerge></filter>
<mask id="flap"><rect x="-300" y="-250" width="600" height="500" fill="#fff"/><path d="M-222 -120 L0 58 L222 -120" fill="none" stroke="#000" stroke-width="44" stroke-linecap="round" stroke-linejoin="round"/></mask>
</defs>
<rect x="3" y="3" width="1018" height="1018" rx="222" fill="url(#tile)" stroke="#1c3a24" stroke-width="6"/>
<g transform="{place}" filter="url(#glow)"><rect x="-236" y="-164" width="472" height="328" rx="34" fill="#3bf07a" mask="url(#flap)"/></g>
{name}
</svg>"""


def draw(named: bool, folder: pathlib.Path) -> Image.Image:
    source = HERE / ("acmail.svg" if named else "acmail-small.svg")
    source.write_text(svg(named), encoding="utf-8", newline="\n")
    page, shot = folder / f"{source.stem}.html", folder / f"{source.stem}.png"
    page.write_text(f"<style>body{{margin:0}}svg{{display:block}}</style>{svg(named)}", encoding="utf-8")
    subprocess.run([EDGE, "--headless", "--disable-gpu", f"--user-data-dir={folder / 'edge'}", "--default-background-color=00000000",
                    "--window-size=1024,1024", f"--screenshot={shot}", page.as_uri()], check=True, timeout=40, capture_output=True)
    return Image.open(shot).convert("RGBA")


def main() -> None:
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
        large, small = draw(True, pathlib.Path(temp)), draw(False, pathlib.Path(temp))
    pictures = {size: (large if size > 64 else small).resize((size, size), Image.LANCZOS) for size in (512, 256, 128, 64, 48, 32, 24, 16)}
    pictures[512].save(HERE / "acmail-512.png", optimize=True)
    icon = [pictures[s] for s in (256, 128, 64, 48, 32, 24, 16)]
    icon[0].save(ICON, sizes=[i.size for i in icon], append_images=icon[1:])
    if len(sys.argv) > 1:  # A sheet for looking at every size at once.
        sheet = Image.new("RGBA", (1000, 540), "#8a8f98")
        sheet.paste(pictures[512], (14, 14), pictures[512])
        x = 550
        for size, y in ((256, 14), (128, 290), (64, 290), (48, 290), (32, 290), (24, 440), (16, 440)):
            x = 550 if size in (256, 128, 24) else x
            sheet.paste(pictures[size], (x, y), pictures[size])
            x += size + 20
        sheet.save(sys.argv[1])


if __name__ == "__main__":
    main()
