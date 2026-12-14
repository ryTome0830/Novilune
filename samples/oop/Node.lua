local oop = require("oop")
--- @class Object
local Object = oop.Object
--- @class Vector2
local Vector2 = oop.Vector2

--- @class Node : Object
--- @field id integer
--- @field name string
--- @field position Vector2
--- @field rotation number
--- @field scale Vector2
--- @field zIndex number
--- @field private _parent Node?
--- @field private _children Node[]
--- @field private _enabled boolean
--- @field private _isReady boolean
--- @field private _destroyed boolean
--- @overload fun(name: string?): Node
local Node = Object:Extend()
Node.__index = Node
Node.__name = "Node"

Node._NextId = 0


--- @protected
--- @param name? string
function Node:Init(name)
    Node.super.Init(self)

    self.id = Node._NextId
    Node._NextId = Node._NextId + 1

    self.name = name or "Node"
    self.position = Vector2.Zero()
    self.rotation = 0
    self.scale = Vector2.One()
    self.zIndex = 0

    self._parent = nil
    self._children = {}
    self._enabled = true
    self._isReady = false
    self._destroyed = false
end

-- =====================
-- Getter / Setter
-- =====================

--- @return Node?
function Node:GetParent() return self._parent end

--- @return Node[]
function Node:GetChildren()
    local children = {}
    for i, child in ipairs(self._children) do
        children[i] = child
    end
    return children
end

--- @return integer
function Node:GetChildrenCount() return #self._children end

--- @param index integer
--- @return Node?
function Node:GetChildByIndex(index) return self._children[index] end

--- @param id integer
--- @return Node?
function Node:GetChildById(id)
    for _, child in ipairs(self._children) do
        if child.id == id then return child end
    end
    return nil
end

--- @param name string
--- @return Node?
function Node:GetChildByName(name)
    for _, child in ipairs(self._children) do
        if child.name == name then return child end
    end
    return nil
end

--- @param parent Node?
function Node:SetParent(parent)
    -- assert(not self._destroyed, "Cannot reparent a destroyed Node")
    -- assert(parent == nil or parent:Is(Node)"Parent must be a Node or nil")

    if parent == self._parent then return end
    local ancestor = parent
    while ancestor do
        -- assert(ancestor ~= self, "Cannot set a Node as its own ancestor")
        -- assert(not ancestor._destroyed, "Cannot parent under a destroyed Node")
        ancestor = ancestor._parent
    end
    if self._parent then
        local siblings = self._parent._children
        for i, child in ipairs(siblings) do
            if child == self then
                table.remove(siblings, i)
                break
            end
        end
    end
    self._parent = parent
    if parent then
        parent._children[#parent._children + 1] = self
    end
end

--- @param child Node
function Node:AddChild(child)
    child:SetParent(self)
end

--- @param child Node
--- @return boolean
function Node:RemoveChild(child)
    if not child or child._parent ~= self then return false end
    child:SetParent(nil)
    return true
end

--- @param enabled boolean
function Node:SetActive(enabled)
    -- assert(type(enabled) == "boolean", "enabled must be boolean")
    -- assert(not self._destroyed, "Cannot activate a destroyed Node")
    if self._enabled == enabled then return end
    self._enabled = enabled
    if enabled then self:OnEnabled() else self:OnDisabled() end
end

--- @return boolean
function Node:IsEnabled()
    return self._enabled
end

--- @return boolean
function Node:IsActiveInHierarchy()
    local node = self
    while node do
        if not node._enabled or node._destroyed then return false end
        node = node._parent
    end
    return true
end


-- =====================
-- ライフサイクル
-- =====================

function Node:Ready() end

function Node:Update() end

function Node:FixedUpdate() end

function Node:Draw() end

function Node:Destroy()
    if self._destroyed then return end
    self._destroyed = true
end



function Node:OnEnabled() end

function Node:OnDisabled() end

function Node:OnDestroy() end




--- @return string
function Node:__tostring()
    return string.format("Node(id: %s, name: %s)", self.id, self.name)
end


return Node
