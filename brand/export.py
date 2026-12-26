"""從管理頁淺色 SVG 匯出 NextCueX 品牌素材。"""

from pathlib import Path

import gi

gi.require_version("GdkPixbuf", "2.0")
from gi.repository import GdkPixbuf

brand = Path(__file__).resolve().parent
web = brand.parent / "src/NextCueX.Host/wwwroot"
admin = brand.parent / "src/NextCueX.Host/adminroot"
source = (web / "icon.svg").read_text()


# 每個尺寸直接從向量繪製，避免用較小的點陣圖放大。
def render(svg, size, target):
    loader = GdkPixbuf.PixbufLoader.new_with_type("svg")
    loader.set_size(size, size)
    loader.write(svg.encode())
    loader.close()
    loader.get_pixbuf().savev(str(target), "png", [], [])


for folder in ("svg", "png", "chatgpt"):
    (brand / folder).mkdir(exist_ok=True)

for name, base, tip in [
    ("light", "#00694A", "#39BA88"),
    ("dark", "#72CFA7", "#C8F87E"),
    ("ink", "#14231B", "#14231B"),
    ("white", "#FFFFFF", "#FFFFFF"),
]:
    svg = source.replace("#00694A", base).replace("#39BA88", tip)
    (brand / "svg" / f"{name}.svg").write_text(svg)
    for size in (16, 24, 32, 48, 64, 128, 256, 512, 1024):
        render(svg, size, brand / "png" / f"{name}-{size}.png")
    if name == "dark":
        (web / "icon-dark.svg").write_text(svg)
        (admin / "icon-dark.svg").write_text(svg)
        (admin / "icon.svg").write_text(source)
    if name in ("light", "dark"):
        suffix = "-dark" if name == "dark" else ""
        for role, size in (("logo", 512), ("icon", 128)):
            (brand / "chatgpt" / f"{role}{suffix}.png").write_bytes(
                (brand / "png" / f"{name}-{size}.png").read_bytes()
            )

# 手機啟動器會自行裁切圖形；保留白底安全區，避免圓形遮罩切掉右上角。
mobile = source.replace('viewBox="0 0 64 64"', 'viewBox="-16 -16 96 96"').replace(
    "<title>", '<rect x="-16" y="-16" width="96" height="96" fill="white"/><title>'
)
render(mobile, 180, web / "apple-touch-icon.png")
render(mobile, 192, web / "icon-192.png")
