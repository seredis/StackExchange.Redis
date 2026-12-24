-- a comment with names: notglobal1
--[[ a long comment
  notglobal2 ]] local a = real1
--[==[ level 2 ]] still comment notglobal3 ]==] local b = real2
local s1 = "escaped \" quote notglobal4"
local s2 = 'single \' notglobal5'
local s3 = "line\
continued notglobal6"
local s4 = [[ multi
line notglobal7 ]]
local n1, n2, n3, n4, n5 = 0xFF, 1e10, .5, 3.14e-2, 0x1p4
local r = real3..real4
local dots = real5 .. 1
return a, b, s1, s2, s3, s4, n1, n2, n3, n4, n5, r, dots
