local counter = 0
local function make()
  local n = 0
  return function(step)
    n = n + (step or 1)
    counter = counter + 1
    return n, counter, outer_free
  end
end
local obj = {}
function obj.method(self2) return self2, missing_global end
function obj:m2() return self, upvalue_less end
local mt = setmetatable({}, { __index = function(t, k) return rawget(t, k) or fallback end })
for _, step in ipairs({1, 2}) do
  local inner = make()
  inner(step)
end
return make, obj, mt
