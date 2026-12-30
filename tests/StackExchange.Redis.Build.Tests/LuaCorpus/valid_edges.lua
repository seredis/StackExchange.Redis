local s = "\255\0\65"
local t = { [1] = 2 }
(t).x = 1
local function v(...) return ..., arg end
for i = 1, 2 do repeat break until true end
return s, t, v, 0x1p4, 1.e5, .5e-1
