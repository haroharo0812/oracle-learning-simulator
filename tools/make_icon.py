# アプリのアイコン(赤いデータベースの円柱＋SQL プロンプト)を生成して app.ico に保存する
from PIL import Image, ImageDraw

S = 1024
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)
red, light, dark = (199, 70, 52, 255), (236, 125, 104, 255), (150, 45, 35, 255)
x0, x1 = 150, 874
eh = 190  # 楕円の高さ
top, bottom = 140, 860
d.rectangle([x0, top + eh // 2, x1, bottom - eh // 2], fill=red)
d.ellipse([x0, bottom - eh, x1, bottom], fill=dark)
d.rectangle([x0, top + eh // 2, x1, bottom - eh // 2 - 40], fill=red)
for y in (380, 590):  # 円柱の段の線
    d.arc([x0 + 10, y - eh // 2, x1 - 10, y + eh // 2], 0, 180, fill=(255, 255, 255, 235), width=26)
d.ellipse([x0, top, x1, top + eh], fill=light)
# 端末のプロンプト(黒い四角に「>_」)
bx0, by0, bx1, by1 = 470, 560, 960, 960
d.rounded_rectangle([bx0, by0, bx1, by1], radius=60, fill=(30, 33, 38, 255), outline=(255, 255, 255, 255), width=22)
d.line([(560, 680), (660, 760), (560, 840)], fill=(120, 200, 255, 255), width=46, joint="curve")
d.line([(700, 850), (860, 850)], fill=(255, 214, 102, 255), width=46)

out = r"C:\Users\HideoA\Desktop\Calude\oracle-learning-simulator\src\OracleSim.App\app.ico"
img.save(out, sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
img.resize((256, 256), Image.LANCZOS).save(out.replace("app.ico", "app_preview.png"))
print("saved", out)
