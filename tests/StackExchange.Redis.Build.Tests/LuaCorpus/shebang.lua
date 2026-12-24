#!lua flags=no-writes
local v = redis.call('GET', key)
return v
