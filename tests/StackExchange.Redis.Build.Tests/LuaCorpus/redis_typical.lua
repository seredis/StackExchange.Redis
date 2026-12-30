local current = redis.call('GET', KEYS[1])
if current == ARGV[1] then
  return redis.call('DEL', KEYS[1])
end
local limit = tonumber(ARGV[2])
local count = redis.call('INCR', KEYS[2])
if count == 1 then redis.call('PEXPIRE', KEYS[2], ARGV[3]) end
local res = {}
for i, v in ipairs(redis.call('LRANGE', KEYS[3], 0, -1)) do
  res[#res + 1] = cjson.decode(v).name
end
local ok, err = pcall(function() return redis.call('PING') end)
return { count <= limit, res, ok, err, cjson.encode({ a = 1 }), string.format('%d', count), math.floor(1.5) }
