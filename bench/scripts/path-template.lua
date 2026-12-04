-- wrk script: every request gets a path from WRK_PATH_TEMPLATE with "{rand}" replaced by a
-- random number, e.g. WRK_PATH_TEMPLATE=/block/20/x{rand} -> /block/20/x83412, /block/20/x5170, ...
local template = os.getenv("WRK_PATH_TEMPLATE") or "/"
local counter = 0

function init(args)
    math.randomseed(os.time() + math.floor(os.clock() * 1000000))
end

request = function()
    counter = counter + 1
    local path = template:gsub("{rand}", tostring(math.random(1, 1000000000)) .. tostring(counter))
    return wrk.format("GET", path)
end
