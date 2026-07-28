import numpy as np
from PIL import Image
from scipy.ndimage import label, gaussian_filter

SRC = "Шенген виза 4.jpg"
OUT = "DesktopPet/Assets/pet_face.png"

im = Image.open(SRC).convert("RGB")
arr = np.array(im).astype(np.float32)
h, w, _ = arr.shape

minc = arr.min(axis=2)
bg_like = minc >= 252

# Seed background from the full top row and left/right columns (never the
# bottom row -- that's known garment fabric). At this threshold the ribbed
# turtleneck never reaches background brightness, so connectivity naturally
# stops at the true silhouette without leaking into the fabric.
seed_mask = np.zeros((h, w), dtype=bool)
seed_mask[0, :] = True
seed_mask[:, 0] = True
seed_mask[:, w - 1] = True

labeled, num = label(bg_like)
seed_labels = set(labeled[seed_mask & bg_like].tolist())
seed_labels.discard(0)
bg_region = np.isin(labeled, list(seed_labels))

# Feather the cutout edge: blur the binary mask so hair-fine edges get
# partial alpha instead of a hard jagged cutoff.
mask_f = bg_region.astype(np.float32)
blurred = gaussian_filter(mask_f, sigma=1.2)
alpha = np.clip((1.0 - blurred) * 255.0, 0, 255)

# Fully solid where clearly not background and far from any bg pixel;
# fully transparent where deep inside the background region.
far_bg = gaussian_filter(mask_f, sigma=4.0) > 0.98
alpha[far_bg] = 0
far_fg = gaussian_filter((1 - mask_f), sigma=4.0) > 0.98
alpha[far_fg] = 255

# De-spill: edge pixels were blended with white background during capture/
# JPEG compression; un-mix that white contribution so no light halo remains.
a_norm = (alpha / 255.0)[..., None]
edge = (alpha > 0) & (alpha < 255)
despilled = arr.copy()
safe_a = np.clip(a_norm, 0.15, 1.0)
despilled = np.clip((arr - 255.0 * (1 - safe_a)) / safe_a, 0, 255)
out_rgb = np.where(edge[..., None], despilled, arr)

rgba = np.dstack([out_rgb, alpha]).astype(np.uint8)
out_im = Image.fromarray(rgba, mode="RGBA")

ys, xs = np.where(alpha > 8)
top, bottom = ys.min(), ys.max()
left, right = xs.min(), xs.max()
margin_x = int((right - left) * 0.06)
margin_top = int((bottom - top) * 0.04)
left = max(0, left - margin_x)
right = min(w - 1, right + margin_x)
top = max(0, top - margin_top)
bottom = h - 1  # keep the frame's bottom edge (shoulders/torso run to it)

cropped = out_im.crop((left, top, right + 1, bottom + 1))

target_w = 320
scale = target_w / cropped.width
target_h = int(cropped.height * scale)
cropped = cropped.resize((target_w, target_h), Image.LANCZOS)

# The photo's shoulders run full-bleed to the frame edges, much wider than
# the drawn torso the renderer attaches below them -- left uncorrected they
# stick out past it like airplane wings. Taper the alpha mask inward on the
# bottom rows so the photo's shoulder width tapers down to roughly match the
# renderer's torso width (PetRenderer's shoulder anchors sit ~22px in from
# each edge of a 140px-wide display image, i.e. a ~110px half-width at the
# same 320px-wide scale used here).
arr2 = np.array(cropped).astype(np.float32)
h2, w2, _ = arr2.shape
alpha2 = arr2[:, :, 3]
center = w2 / 2.0
y0, y1 = int(h2 * 0.746), int(h2 * 0.920)  # taper band, tuned to this crop's proportions
big_half = w2
target_half = 110.0 * (w2 / 320.0)
feather = 3.0
ys2 = np.arange(h2, dtype=np.float32)
xs2 = np.arange(w2, dtype=np.float32)
t = np.clip((ys2 - y0) / (y1 - y0), 0, 1)
limit = big_half + (target_half - big_half) * t
dist = np.abs(xs2[None, :] - center) - limit[:, None]
mult = np.clip(1 - dist / feather, 0, 1)
mult = np.where(dist <= 0, 1.0, mult)
alpha2 *= mult
arr2[:, :, 3] = alpha2
cropped = Image.fromarray(np.clip(arr2, 0, 255).astype(np.uint8), mode="RGBA")

import os
os.makedirs(os.path.dirname(OUT), exist_ok=True)
cropped.save(OUT)
print("saved", OUT, cropped.size)
