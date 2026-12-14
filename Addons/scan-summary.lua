local file = assert(io.open(assert(arg[1], "pass the scan CSV path"), "r"))
local header = file:read("*l")
assert(header and header:gsub("\r$", "") == "File Offset,Address,Module Offset,Current,Previous", "unexpected CSV format")

local count = 0
local preview = {}
for raw in file:lines() do
  local offset, _, module, current = raw:match("^([^,]*),([^,]*),([^,]*),([^,]*),")
  assert(offset, "invalid match row")
  count = count + 1
  if #preview < 5 then
    local label = module ~= "" and module or offset
    preview[#preview + 1] = label .. " = " .. current
  end
end
file:close()

print(string.format("Matches: %d", count))
for _, label in ipairs(preview) do print(label) end
