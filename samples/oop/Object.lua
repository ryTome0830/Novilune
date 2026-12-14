--- @class Object
--- @field super Object
local Object = {}
Object.__index = Object
Object.__name = "Object"

setmetatable(Object, {
    __tostring = function (cls)
        return cls.__name or cls
    end
})

--- @protected
--- @param ... any
function Object:Init(...)

end


function Object:Extend()
    local cls = {}
    for k, v in pairs(self) do
        if k:find("__") == 1 then
            cls[k] = v
        end
    end
    cls.__index = cls
    cls.super = self

    setmetatable(cls, self)
    return cls
end

function Object:implement(...)
    for _, cls in pairs({...}) do
        for k, v in pairs(cls) do
            if self[k] == nil and type(v) == "function" then
                self[k] = v
            end
        end
    end
end


--- @return boolean
function Object:Is(class)
    local mt = getmetatable(self)
    while mt do
        if mt == class then
            return true
        end
        mt = getmetatable(mt)
    end
    return false
end



function Object:__tostring()
    return self.__name or self
end


function Object:__call(...)
    local instance = setmetatable({}, self)
    instance:Init(...)
    return instance
end


return Object