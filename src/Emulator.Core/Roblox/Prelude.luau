--!nonstrict
-- Roblox value types for the executor emulator.
--
-- These are implemented in Luau rather than through the C API on purpose. They are
-- pure value types: arithmetic, comparison and a handful of derived properties, with no
-- host state behind them. Expressing that in Luau is a fraction of the code of the
-- equivalent pushes and metatable wiring from C#, it runs inside the same VM a script
-- sees, and it is compiled by the real Luau compiler at startup so any mistake here
-- surfaces immediately rather than at first use.
--
-- Instance, game and the services are NOT here: those are backed by a managed object
-- graph so the Environment Explorer can display the tree without executing Luau.

local Prelude = {}

-- The few things these types need that Luau cannot answer, passed in by RobloxApi: typeOf
-- (the function `typeof` is, taken from here so a script replacing the global does not
-- change what these types accept), the clock in milliseconds, and the local time zone.
local host = ...

-- Luau's own. The one scripts get answers "userdata" for the tables made in this file.
local type = type

-- Forward declarations so the types can refer to one another.
local Vector3, Vector2, CFrame, Color3, UDim, UDim2

-- EnumType is a reference to the Enum, not its name, so the name comes from the Enum's
-- own tostring - "Enum.NormalId" with the first five characters taken off. Reading it raw
-- matters: these are reached with a value a script chose, and an __index of its own would
-- otherwise run inside a constructor.
local function enumNameOf(value)
    local enumType = type(value) == "table" and rawget(value, "EnumType") or nil
    return type(enumType) == "table" and string.sub(tostring(enumType), 6) or nil
end

local function isEnumItem(value, enumName)
    return host.typeOf(value) == "EnumItem" and enumNameOf(value) == enumName
end

-- A numeric string is accepted because Luau's own library functions accept one. The level
-- blames whoever called the constructor.
local function numberArgument(value, index, functionName)
    local number = type(value) == "string" and tonumber(value) or value
    if type(number) ~= "number" then
        error(string.format("invalid argument #%d to '%s' (number expected, got %s)",
            index, functionName, host.typeOf(value)), 3)
    end
    return number
end

-- For the members documented as storing or taking an integer, "truncated toward zero".
local function truncate(value)
    return (math.modf(value))
end

-- A second name for a function, as its own object.
--
-- Roblox registers every alias of a method separately, so two names there never answer
-- with one function: `BrickColor.Random ~= BrickColor.random`. Several anti-tamper
-- routines compare exactly that pair and treat equality as proof of a faked environment,
-- which is how this was found - storing the same closure under both names was the whole
-- of what three of them detected in the twenty-ninth round.
--
-- It is a clone rather than a `return f(...)` forwarder, which was written first and was
-- wrong: Luau has no proper tail calls, so the forwarder's frame stays on the stack and
-- shifts the error level of everything it forwards to. `Vector3.fromNormalId("x")` then
-- blamed this file where `Vector3.FromNormalId("x")` blamed the caller - measured, not
-- reasoned about. A clone shares the prototype and the upvalues, so it is the same code
-- at the same depth, and only the identity differs.
local aliasOf = host.cloneFunction

-- Roblox's value types are read-only and raise on a member they do not have. The datatype
-- pages document the first - every field table on them says "read only" - and say nothing
-- at all about the second; a client does both, so the second is measured behaviour rather
-- than a quoted rule, and it is written down here because it is not in the docs. The
-- alternative was worse either way: a field write moved nothing and said nothing, and a
-- member this file was missing read as nil and failed somewhere unrelated to the mistake.
--
-- `members` names what the type answers beyond its stored fields - the aliases and the
-- derived properties - so a refused write can tell a read-only field from a member that
-- does not exist. Those are two different mistakes with two different fixes, and a single
-- message for both would send a reader the wrong way.
--
-- __newindex alone does not seal anything, which is worth stating because the first
-- attempt at this did exactly that and passed its own read test while `v.X = 0` still
-- went through: Luau consults __newindex only for a key the table does not hold, and a
-- stored field is one it holds (luaV_settable in lvmutils.cpp checks `readonly` on that
-- path and the metamethod on the other). So a stored field is refused by freezing the
-- value in `sealed` below, and __newindex here covers the aliases, the derived properties
-- and a name the type does not have. The two paths word it differently - Luau's own
-- "attempt to modify a readonly table" against the messages here - and neither wording
-- has been measured against a client, only the fact that both refuse.
--
-- The level is 2 in both: a metamethod is called by the indexing site itself with no frame
-- in between, so 2 blames the script's line. Do not route either message through a helper
-- of its own - Luau has no proper tail calls, so the helper's frame would stay on the
-- stack and shift the blame to this file, which is exactly what aliasOf above is about.
local function sealFields(meta, members)
    meta.__newindex = function(self, key, _)
        if (type(self) == "table" and rawget(self, key) ~= nil) or members[key] ~= nil or rawget(meta, key) ~= nil then
            error(string.format("%s.%s is read-only", meta.__type, tostring(key)), 2)
        end

        error(string.format("%s is not a valid member of %s", tostring(key), meta.__type), 2)
    end
end

-- Construction for a sealed type: the metatable goes on and the value is frozen. The
-- components stay as plain fields under their real names because the managed side reads
-- them with the raw getters and must keep doing so - landmines 17 and 22 - so hiding them
-- behind the metatable was never an option.
local sealed = host.seal

-- ---------------------------------------------------------------------------
-- Vector3
-- ---------------------------------------------------------------------------

-- Every value type's metatable carries __type, which is what `typeof` reports. Without
-- it the only thing left to go on is the shape of the fields, and two types can share a
-- shape - a UDim2's X and Y against a Vector2's.
--
-- A Vector3 is not a table like the rest: it is Luau's own `vector`, as it is in Roblox. So
-- `type` answers "vector", the components are single precision, two equal ones are the same
-- value to rawequal and to a table key, and the arithmetic is the VM's. The metatable belongs
-- to the whole type, and the VM asks it only for what it does not do itself: a name that is not a
-- constant X, Y or Z, a write, a tostring.
local Vector3Meta = { __type = "Vector3", __metatable = "The metatable is locked" }

-- A copy, so that a script replacing the global does not change what a Vector3 answers.
local vectorLibrary = table.clone(vector)
local createVector = vectorLibrary.create

-- What is not a number counts as 0, nil included.
local function component(value): number
    return type(value) == "string" and tonumber(value) or 0
end

local function newVector3(x: number, y: number, z: number)
    return createVector(
        type(x) == "number" and x or component(x),
        type(y) == "number" and y or component(y),
        type(z) == "number" and z or component(z))
end

local function isVector3(v)
    return type(v) == "vector"
end

function Vector3Meta.__tostring(a)
    return string.format("%g, %g, %g", a.X, a.Y, a.Z)
end

-- Deprecated in Roblox and still present.
local Vector3Aliases = { x = "X", y = "Y", z = "Z", magnitude = "Magnitude", unit = "Unit" }

-- Magnitude and Unit are properties in Roblox, not methods. The unit of a zero vector has nan
-- components there, which is what vector.normalize answers too.
function Vector3Meta.__index(self, key)
    key = Vector3Aliases[key] or key

    if key == "Magnitude" then
        return vectorLibrary.magnitude(self)
    elseif key == "Unit" then
        return vectorLibrary.normalize(self)
    elseif key == "X" then
        -- The VM answers `v.X` itself, but only where the name is a constant in the code:
        -- `v[axis]` comes here. These three reads are the first kind.
        return self.X
    elseif key == "Y" then
        return self.Y
    elseif key == "Z" then
        return self.Z
    end

    local member = rawget(Vector3Meta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of Vector3", 2)
    end

    return member
end

sealFields(Vector3Meta, {
    X = true, Y = true, Z = true, Magnitude = true, Unit = true,
    x = true, y = true, z = true, magnitude = true, unit = true,
})

function Vector3Meta:Dot(other)
    return vectorLibrary.dot(self, other)
end

function Vector3Meta:Cross(other)
    return vectorLibrary.cross(self, other)
end

function Vector3Meta:Lerp(other, alpha)
    return self + (other - self) * alpha
end

-- "A hybrid epsilon that scales relative to the magnitude of each component", which is as
-- much as the page says. Scaling by the larger of the two, and never by less than 1, is the
-- reading that is symmetric and still absolute near zero, where a purely relative tolerance
-- would call nothing equal.
local function fuzzyEqual(a, b, epsilon)
    return a == b or math.abs(a - b) <= epsilon * math.max(1, math.abs(a), math.abs(b))
end

function Vector3Meta:FuzzyEq(other, epsilon)
    epsilon = epsilon or 1e-5
    return fuzzyEqual(self.X, other.X, epsilon)
        and fuzzyEqual(self.Y, other.Y, epsilon)
        and fuzzyEqual(self.Z, other.Z, epsilon)
end

-- atan2 rather than acos of the normalised dot product: it needs no unit vectors and does
-- not lose its precision near 0 and pi.
function Vector3Meta:Angle(other, axis)
    local cross = self:Cross(other)
    local angle = math.atan2(cross.Magnitude, self:Dot(other))
    if axis and cross:Dot(axis) < 0 then
        return -angle
    end
    return angle
end

function Vector3Meta:Abs()
    return newVector3(math.abs(self.X), math.abs(self.Y), math.abs(self.Z))
end

function Vector3Meta:Floor()
    return newVector3(math.floor(self.X), math.floor(self.Y), math.floor(self.Z))
end

function Vector3Meta:Ceil()
    return newVector3(math.ceil(self.X), math.ceil(self.Y), math.ceil(self.Z))
end

function Vector3Meta:Sign()
    return newVector3(math.sign(self.X), math.sign(self.Y), math.sign(self.Z))
end

function Vector3Meta:Max(...)
    local x, y, z = self.X, self.Y, self.Z
    for index = 1, select("#", ...) do
        local other = select(index, ...)
        x, y, z = math.max(x, other.X), math.max(y, other.Y), math.max(z, other.Z)
    end
    return newVector3(x, y, z)
end

function Vector3Meta:Min(...)
    local x, y, z = self.X, self.Y, self.Z
    for index = 1, select("#", ...) do
        local other = select(index, ...)
        x, y, z = math.min(x, other.X), math.min(y, other.Y), math.min(z, other.Z)
    end
    return newVector3(x, y, z)
end

Vector3Meta.lerp = aliasOf(Vector3Meta.Lerp)
Vector3Meta.isClose = aliasOf(Vector3Meta.FuzzyEq)

host.setVectorMetatable(Vector3Meta)

Vector3 = {
    new = newVector3,
    zero = newVector3(0, 0, 0),
    one = newVector3(1, 1, 1),
    xAxis = newVector3(1, 0, 0),
    yAxis = newVector3(0, 1, 0),
    zAxis = newVector3(0, 0, 1),
}

-- The methods under their deprecated library names: the first vector is the receiver.
Vector3.max = aliasOf(Vector3Meta.Max)
Vector3.min = aliasOf(Vector3Meta.Min)

local NormalIdVectors = {
    Right = newVector3(1, 0, 0), Left = newVector3(-1, 0, 0),
    Top = newVector3(0, 1, 0), Bottom = newVector3(0, -1, 0),
    Back = newVector3(0, 0, 1), Front = newVector3(0, 0, -1),
}
local AxisVectors = { X = Vector3.xAxis, Y = Vector3.yAxis, Z = Vector3.zAxis }

-- An item of the enum, or its name, which Roblox takes wherever it takes an item. Anything
-- else raises: the zero vector it used to answer is not a direction, and Enum.KeyCode.X is
-- not an axis. The page does not say what happens, so the wording is this emulator's.
local function directionOf(value, enumName, directions, functionName)
    local name = isEnumItem(value, enumName) and value.Name or value
    local direction = type(name) == "string" and directions[name]
    if not direction then
        error(string.format("invalid argument #1 to '%s' (Enum.%s item expected, got %s)",
            functionName, enumName, host.typeOf(value) == "EnumItem" and tostring(value) or host.typeOf(value)), 3)
    end
    return newVector3(direction.X, direction.Y, direction.Z)
end

function Vector3.FromNormalId(normalId)
    return (directionOf(normalId, "NormalId", NormalIdVectors, "FromNormalId"))
end

function Vector3.FromAxis(axis)
    return (directionOf(axis, "Axis", AxisVectors, "FromAxis"))
end

Vector3.fromNormalId = aliasOf(Vector3.FromNormalId)
Vector3.fromAxis = aliasOf(Vector3.FromAxis)

-- ---------------------------------------------------------------------------
-- Vector2
-- ---------------------------------------------------------------------------

local Vector2Meta = { __type = "Vector2" }

local function newVector2(x: number, y: number)
    return sealed({ X = x or 0, Y = y or 0 }, Vector2Meta)
end

local Vector2Aliases = { x = "X", y = "Y", magnitude = "Magnitude", unit = "Unit" }

function Vector2Meta.__index(self, key)
    if key == "Magnitude" then
        return math.sqrt(self.X * self.X + self.Y * self.Y)
    elseif key == "Unit" then
        local m = math.sqrt(self.X * self.X + self.Y * self.Y)
        if m == 0 then
            return newVector2(0 / 0, 0 / 0)
        end
        return newVector2(self.X / m, self.Y / m)
    end

    local alias = Vector2Aliases[key]
    if alias then
        return self[alias]
    end

    local member = rawget(Vector2Meta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of Vector2", 2)
    end

    return member
end

sealFields(Vector2Meta, {
    Magnitude = true, Unit = true,
    x = true, y = true, magnitude = true, unit = true,
})

function Vector2Meta.__add(a, b) return newVector2(a.X + b.X, a.Y + b.Y) end
function Vector2Meta.__sub(a, b) return newVector2(a.X - b.X, a.Y - b.Y) end
function Vector2Meta.__unm(a) return newVector2(-a.X, -a.Y) end
function Vector2Meta.__eq(a, b) return a.X == b.X and a.Y == b.Y end
function Vector2Meta.__tostring(a) return string.format("%g, %g", a.X, a.Y) end

function Vector2Meta.__mul(a, b)
    if type(a) == "number" then
        return newVector2(a * b.X, a * b.Y)
    elseif type(b) == "number" then
        return newVector2(a.X * b, a.Y * b)
    end
    return newVector2(a.X * b.X, a.Y * b.Y)
end

function Vector2Meta.__div(a, b)
    if type(b) == "number" then
        return newVector2(a.X / b, a.Y / b)
    end
    return newVector2(a.X / b.X, a.Y / b.Y)
end

-- Not on Roblox's Vector2 page, which lists `//` for Vector3 alone. Luraph v15.2 floors one
-- Vector2 by another as a fingerprint, spins in its detection loop when that raises, and goes on
-- to its next probe when it answers - so the clients it was written against have it. That is
-- inferred from Luraph, not yet measured in Studio. Component-wise, as Vector3's.
function Vector2Meta.__idiv(a, b)
    if type(a) == "number" then
        return newVector2(a // b.X, a // b.Y)
    elseif type(b) == "number" then
        return newVector2(a.X // b, a.Y // b)
    end
    return newVector2(a.X // b.X, a.Y // b.Y)
end

function Vector2Meta:Dot(other) return self.X * other.X + self.Y * other.Y end

function Vector2Meta:Lerp(other, alpha)
    return newVector2(self.X + (other.X - self.X) * alpha, self.Y + (other.Y - self.Y) * alpha)
end

-- A scalar, where Vector3's is a vector.
function Vector2Meta:Cross(other) return self.X * other.Y - self.Y * other.X end

function Vector2Meta:Angle(other, isSigned)
    local angle = math.atan2(self:Cross(other), self:Dot(other))
    return isSigned and angle or math.abs(angle)
end

function Vector2Meta:Abs() return newVector2(math.abs(self.X), math.abs(self.Y)) end
function Vector2Meta:Ceil() return newVector2(math.ceil(self.X), math.ceil(self.Y)) end
function Vector2Meta:Floor() return newVector2(math.floor(self.X), math.floor(self.Y)) end
function Vector2Meta:Sign() return newVector2(math.sign(self.X), math.sign(self.Y)) end

function Vector2Meta:Max(...)
    local x, y = self.X, self.Y
    for index = 1, select("#", ...) do
        local other = select(index, ...)
        x, y = math.max(x, other.X), math.max(y, other.Y)
    end
    return newVector2(x, y)
end

function Vector2Meta:Min(...)
    local x, y = self.X, self.Y
    for index = 1, select("#", ...) do
        local other = select(index, ...)
        x, y = math.min(x, other.X), math.min(y, other.Y)
    end
    return newVector2(x, y)
end

-- Absolute, unlike Vector3's: the two pages describe different comparisons.
function Vector2Meta:FuzzyEq(other, epsilon)
    epsilon = epsilon or 1e-5
    if not (epsilon > 0 and epsilon <= 0.1) then
        error("Vector2:FuzzyEq epsilon must be positive and no greater than 0.1", 2)
    end
    return math.abs(self.X - other.X) <= epsilon and math.abs(self.Y - other.Y) <= epsilon
end

Vector2Meta.lerp = aliasOf(Vector2Meta.Lerp)

Vector2 = {
    new = newVector2,
    zero = newVector2(0, 0),
    one = newVector2(1, 1),
    xAxis = newVector2(1, 0),
    yAxis = newVector2(0, 1),
    max = Vector2Meta.Max,
    min = Vector2Meta.Min,
}

-- ---------------------------------------------------------------------------
-- CFrame
--
-- Stored as a position plus a 3x3 rotation matrix in row-major order, which is the
-- order CFrame:components() reports after the three position values.
-- ---------------------------------------------------------------------------

local CFrameMeta = { __type = "CFrame" }

local function newCFrameRaw(x, y, z, r00, r01, r02, r10, r11, r12, r20, r21, r22)
    return sealed({
        X = x, Y = y, Z = z,
        R00 = r00, R01 = r01, R02 = r02,
        R10 = r10, R11 = r11, R12 = r12,
        R20 = r20, R21 = r21, R22 = r22,
    }, CFrameMeta)
end

local function identityCFrame(x, y, z)
    return newCFrameRaw(x or 0, y or 0, z or 0, 1, 0, 0, 0, 1, 0, 0, 0, 1)
end

local function cframeAlong(eye, direction, up)
    up = up or Vector3.yAxis

    local forward = direction.Unit
    local right = forward:Cross(up)

    -- A forward vector parallel to `up` leaves no valid right vector; fall back to a
    -- different reference axis instead of producing nan components.
    if right.Magnitude < 1e-6 then
        right = forward:Cross(Vector3.zAxis)
        if right.Magnitude < 1e-6 then
            right = forward:Cross(Vector3.xAxis)
        end
    end

    right = right.Unit
    local trueUp = right:Cross(forward).Unit

    -- Roblox's look vector is the negative Z axis of the rotation matrix.
    return newCFrameRaw(
        eye.X, eye.Y, eye.Z,
        right.X, trueUp.X, -forward.X,
        right.Y, trueUp.Y, -forward.Y,
        right.Z, trueUp.Z, -forward.Z
    )
end

local function cframeFromLookAt(eye, target, up)
    return cframeAlong(eye, target - eye, up)
end

local CFrameAliases = {
    x = "X", y = "Y", z = "Z",
    lookVector = "LookVector", rightVector = "RightVector", upVector = "UpVector",
}

function CFrameMeta.__index(self, key)
    if key == "Position" or key == "p" then
        return newVector3(self.X, self.Y, self.Z)
    elseif key == "LookVector" then
        return newVector3(-self.R02, -self.R12, -self.R22)
    elseif key == "RightVector" then
        return newVector3(self.R00, self.R10, self.R20)
    elseif key == "UpVector" then
        return newVector3(self.R01, self.R11, self.R21)
    elseif key == "XVector" then
        return newVector3(self.R00, self.R10, self.R20)
    elseif key == "YVector" then
        return newVector3(self.R01, self.R11, self.R21)
    elseif key == "ZVector" then
        return newVector3(self.R02, self.R12, self.R22)
    elseif key == "Rotation" then
        return newCFrameRaw(0, 0, 0,
            self.R00, self.R01, self.R02,
            self.R10, self.R11, self.R12,
            self.R20, self.R21, self.R22)
    end

    local alias = CFrameAliases[key]
    if alias then
        return self[alias]
    end

    local member = rawget(CFrameMeta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of CFrame", 2)
    end

    return member
end

sealFields(CFrameMeta, {
    Position = true, Rotation = true, p = true,
    LookVector = true, RightVector = true, UpVector = true,
    XVector = true, YVector = true, ZVector = true,
    x = true, y = true, z = true,
    lookVector = true, rightVector = true, upVector = true,
})

function CFrameMeta.__mul(a, b)
    if isVector3(b) then
        -- Transform a point into world space.
        return newVector3(
            a.R00 * b.X + a.R01 * b.Y + a.R02 * b.Z + a.X,
            a.R10 * b.X + a.R11 * b.Y + a.R12 * b.Z + a.Y,
            a.R20 * b.X + a.R21 * b.Y + a.R22 * b.Z + a.Z
        )
    end

    -- Compose: rotation multiplies, position is a's position plus a's rotation applied
    -- to b's position.
    return newCFrameRaw(
        a.R00 * b.X + a.R01 * b.Y + a.R02 * b.Z + a.X,
        a.R10 * b.X + a.R11 * b.Y + a.R12 * b.Z + a.Y,
        a.R20 * b.X + a.R21 * b.Y + a.R22 * b.Z + a.Z,

        a.R00 * b.R00 + a.R01 * b.R10 + a.R02 * b.R20,
        a.R00 * b.R01 + a.R01 * b.R11 + a.R02 * b.R21,
        a.R00 * b.R02 + a.R01 * b.R12 + a.R02 * b.R22,

        a.R10 * b.R00 + a.R11 * b.R10 + a.R12 * b.R20,
        a.R10 * b.R01 + a.R11 * b.R11 + a.R12 * b.R21,
        a.R10 * b.R02 + a.R11 * b.R12 + a.R12 * b.R22,

        a.R20 * b.R00 + a.R21 * b.R10 + a.R22 * b.R20,
        a.R20 * b.R01 + a.R21 * b.R11 + a.R22 * b.R21,
        a.R20 * b.R02 + a.R21 * b.R12 + a.R22 * b.R22
    )
end

function CFrameMeta.__add(a, v)
    return newCFrameRaw(a.X + v.X, a.Y + v.Y, a.Z + v.Z,
        a.R00, a.R01, a.R02, a.R10, a.R11, a.R12, a.R20, a.R21, a.R22)
end

function CFrameMeta.__sub(a, v)
    return newCFrameRaw(a.X - v.X, a.Y - v.Y, a.Z - v.Z,
        a.R00, a.R01, a.R02, a.R10, a.R11, a.R12, a.R20, a.R21, a.R22)
end

function CFrameMeta.__eq(a, b)
    return a.X == b.X and a.Y == b.Y and a.Z == b.Z
        and a.R00 == b.R00 and a.R01 == b.R01 and a.R02 == b.R02
        and a.R10 == b.R10 and a.R11 == b.R11 and a.R12 == b.R12
        and a.R20 == b.R20 and a.R21 == b.R21 and a.R22 == b.R22
end

function CFrameMeta.__tostring(a)
    return string.format("%g, %g, %g, %g, %g, %g, %g, %g, %g, %g, %g, %g",
        a.X, a.Y, a.Z, a.R00, a.R01, a.R02, a.R10, a.R11, a.R12, a.R20, a.R21, a.R22)
end

function CFrameMeta:components()
    return self.X, self.Y, self.Z,
        self.R00, self.R01, self.R02,
        self.R10, self.R11, self.R12,
        self.R20, self.R21, self.R22
end

function CFrameMeta:GetComponents()
    return self:components()
end

function CFrameMeta:Inverse()
    -- The rotation part is orthonormal, so its inverse is its transpose and the
    -- inverted position is -(R^T * p).
    local x = -(self.R00 * self.X + self.R10 * self.Y + self.R20 * self.Z)
    local y = -(self.R01 * self.X + self.R11 * self.Y + self.R21 * self.Z)
    local z = -(self.R02 * self.X + self.R12 * self.Y + self.R22 * self.Z)

    return newCFrameRaw(x, y, z,
        self.R00, self.R10, self.R20,
        self.R01, self.R11, self.R21,
        self.R02, self.R12, self.R22)
end

-- Applies `transform` to every value of a tuple. With no values at all it applies it to
-- `default`: PointToWorldSpace() is documented to answer the CFrame's own position, which is
-- what the zero vector gives, and the other five follow the same rule.
local function transformEach(cframe, transform, default, ...)
    local count = select("#", ...)
    if count == 0 then
        return transform(cframe, default)
    elseif count == 1 then
        return transform(cframe, (...))
    end

    local results = table.create(count)
    for index = 1, count do
        results[index] = transform(cframe, (select(index, ...)))
    end
    return table.unpack(results, 1, count)
end

local function rotateVector(cframe, v)
    return newVector3(
        cframe.R00 * v.X + cframe.R01 * v.Y + cframe.R02 * v.Z,
        cframe.R10 * v.X + cframe.R11 * v.Y + cframe.R12 * v.Z,
        cframe.R20 * v.X + cframe.R21 * v.Y + cframe.R22 * v.Z
    )
end

local IDENTITY = identityCFrame(0, 0, 0)

function CFrameMeta:ToWorldSpace(...)
    return transformEach(self, CFrameMeta.__mul, IDENTITY, ...)
end

function CFrameMeta:ToObjectSpace(...)
    return transformEach(self:Inverse(), CFrameMeta.__mul, IDENTITY, ...)
end

function CFrameMeta:PointToWorldSpace(...)
    return transformEach(self, CFrameMeta.__mul, Vector3.zero, ...)
end

function CFrameMeta:PointToObjectSpace(...)
    return transformEach(self:Inverse(), CFrameMeta.__mul, Vector3.zero, ...)
end

function CFrameMeta:VectorToWorldSpace(...)
    return transformEach(self, rotateVector, Vector3.zero, ...)
end

function CFrameMeta:VectorToObjectSpace(...)
    return transformEach(self:Inverse(), rotateVector, Vector3.zero, ...)
end

function CFrameMeta:Orthonormalize()
    -- Gram-Schmidt from the X column. The page does not say which column Roblox keeps, and
    -- it only matters for a matrix that is visibly skewed rather than drifted. Z is the
    -- cross product, so a mirrored matrix comes back as a rotation.
    local x = newVector3(self.R00, self.R10, self.R20).Unit
    local y = newVector3(self.R01, self.R11, self.R21)
    y = (y - x * x:Dot(y)).Unit
    local z = x:Cross(y)

    return newCFrameRaw(self.X, self.Y, self.Z,
        x.X, y.X, z.X,
        x.Y, y.Y, z.Y,
        x.Z, y.Z, z.Z)
end

local function rotationAbout(axis, angle)
    local c, s = math.cos(angle), math.sin(angle)
    local t = 1 - c
    local x, y, z = axis.X, axis.Y, axis.Z

    return newCFrameRaw(0, 0, 0,
        t * x * x + c, t * x * y - s * z, t * x * z + s * y,
        t * x * y + s * z, t * y * y + c, t * y * z - s * x,
        t * x * z - s * y, t * y * z + s * x, t * z * z + c)
end

-- By way of the quaternion, built from its largest component. The shorter formula, which
-- takes the axis from the antisymmetric part of the matrix, has nothing to work with at 180
-- degrees, where that part is zero.
function CFrameMeta:ToAxisAngle()
    local m00, m11, m22 = self.R00, self.R11, self.R22
    local x, y, z, w

    if m00 + m11 + m22 > 0 then
        x, y, z, w = self.R21 - self.R12, self.R02 - self.R20, self.R10 - self.R01, 1 + m00 + m11 + m22
    elseif m00 >= m11 and m00 >= m22 then
        x, y, z, w = 1 + m00 - m11 - m22, self.R01 + self.R10, self.R02 + self.R20, self.R21 - self.R12
    elseif m11 >= m22 then
        x, y, z, w = self.R01 + self.R10, 1 - m00 + m11 - m22, self.R12 + self.R21, self.R02 - self.R20
    else
        x, y, z, w = self.R02 + self.R20, self.R12 + self.R21, 1 - m00 - m11 + m22, self.R10 - self.R01
    end

    -- q and -q are the same rotation; the one with w positive has its angle in [0, pi],
    -- which is what makes Lerp take the shortest arc.
    if w < 0 then
        x, y, z, w = -x, -y, -z, -w
    end

    local length = math.sqrt(x * x + y * y + z * z)
    if length == 0 then
        -- No rotation has no axis. The result is documented as a unit vector, so it is one.
        return newVector3(1, 0, 0), 0
    end
    return newVector3(x / length, y / length, z / length), 2 * math.atan2(length, w)
end

function CFrameMeta:AngleBetween(other)
    local _, angle = (self:Inverse() * other):ToAxisAngle()
    return angle
end

function CFrameMeta:FuzzyEq(other, epsilon)
    epsilon = epsilon or 1e-5
    return math.abs(self.X - other.X) <= epsilon
        and math.abs(self.Y - other.Y) <= epsilon
        and math.abs(self.Z - other.Z) <= epsilon
        and self:AngleBetween(other) <= epsilon
end

function CFrameMeta:Lerp(other, alpha)
    -- Exact at both ends, so a finished tween holds its goal and not a rounding of it.
    if alpha == 0 then
        return newCFrameRaw(self:GetComponents())
    elseif alpha == 1 then
        return newCFrameRaw(other:GetComponents())
    end

    -- Slerp: the rotation from here to there, turned through a fraction of its angle.
    local axis, angle = (self:Inverse() * other):ToAxisAngle()
    local result = self.Rotation
    if angle ~= 0 then
        result *= rotationAbout(axis, angle * alpha)
    end

    -- The position goes in with the rotation rather than being assigned afterwards: a
    -- CFrame refuses a write to its fields now, this one included.
    return newCFrameRaw(
        self.X + (other.X - self.X) * alpha,
        self.Y + (other.Y - self.Y) * alpha,
        self.Z + (other.Z - self.Z) * alpha,
        result.R00, result.R01, result.R02,
        result.R10, result.R11, result.R12,
        result.R20, result.R21, result.R22)
end

function CFrameMeta:ToEulerAnglesXYZ()
    -- Standard XYZ extraction, with the gimbal-lock case handled explicitly.
    local sy = self.R02
    if sy > 1 then sy = 1 elseif sy < -1 then sy = -1 end

    local y = math.asin(sy)

    if math.abs(sy) < 0.9999999 then
        return math.atan2(-self.R12, self.R22), y, math.atan2(-self.R01, self.R00)
    end

    return math.atan2(self.R21, self.R11), y, 0
end

local AXIS_NUMBER = { X = 0, Y = 1, Z = 2 }

-- "XYZ" to 0, 1, 2: the axes in the order their rotations multiply.
local function rotationOrder(order, functionName, argument)
    if order == nil then
        return 0, 1, 2
    end
    if not isEnumItem(order, "RotationOrder") then
        error(string.format("invalid argument #%d to '%s' (Enum.RotationOrder item expected, got %s)",
            argument, functionName, host.typeOf(order)), 3)
    end

    local name = order.Name
    return AXIS_NUMBER[string.sub(name, 1, 1)], AXIS_NUMBER[string.sub(name, 2, 2)], AXIS_NUMBER[string.sub(name, 3, 3)]
end

-- The same extraction for any order. For R = Ri * Rj * Rk the middle angle is alone in entry
-- (i, k), and the sign of every sine flips when i, j, k is an odd permutation of X, Y, Z.
local function eulerAngles(cframe, i, j, k)
    local m = {
        [0] = { [0] = cframe.R00, cframe.R01, cframe.R02 },
        { [0] = cframe.R10, cframe.R11, cframe.R12 },
        { [0] = cframe.R20, cframe.R21, cframe.R22 },
    }
    local sign = (j - i) % 3 == 1 and 1 or -1
    local sine = math.clamp(sign * m[i][k], -1, 1)

    local angles = { [j] = math.asin(sine) }
    if math.abs(sine) < 0.9999999 then
        angles[i] = math.atan2(-sign * m[j][k], m[k][k])
        angles[k] = math.atan2(-sign * m[i][j], m[i][i])
    else
        angles[i] = math.atan2(sign * m[k][j], m[j][j])
        angles[k] = 0
    end
    return angles[0], angles[1], angles[2]
end

function CFrameMeta:ToEulerAngles(order)
    return eulerAngles(self, rotationOrder(order, "ToEulerAngles", 1))
end

function CFrameMeta:ToEulerAnglesYXZ()
    return eulerAngles(self, 1, 0, 2)
end

CFrameMeta.ToOrientation = aliasOf(CFrameMeta.ToEulerAnglesYXZ)

-- Deprecated in Roblox and still present.
for _, name in ipairs({
    "Inverse", "Lerp", "PointToObjectSpace", "PointToWorldSpace", "ToAxisAngle", "ToEulerAngles",
    "ToEulerAnglesXYZ", "ToEulerAnglesYXZ", "ToObjectSpace", "ToOrientation", "ToWorldSpace",
    "VectorToObjectSpace", "VectorToWorldSpace",
}) do
    CFrameMeta[string.lower(string.sub(name, 1, 1)) .. string.sub(name, 2)] = CFrameMeta[name]
end

CFrame = {
    new = function(...)
        local argc = select("#", ...)
        local a, b, c = ...

        -- Every overload but the two that start with a Vector3 is numbers all the way.
        if not isVector3(a) then
            for index = 1, argc do
                local value = select(index, ...)
                if type(value) ~= "number" and (value ~= nil or argc > 3) then
                    local arguments = { ... }
                    arguments[index] = numberArgument(value, index, "new")
                    return CFrame.new(table.unpack(arguments, 1, argc))
                end
            end
        end

        if argc == 0 then
            return identityCFrame(0, 0, 0)
        elseif argc == 1 then
            if isVector3(a) then
                return identityCFrame(a.X, a.Y, a.Z)
            end
            return identityCFrame(a, 0, 0)
        elseif isVector3(a) then
            if argc ~= 2 or not isVector3(b) then
                error(string.format("invalid argument #2 to 'new' (Vector3 expected, got %s)", host.typeOf(b)), 2)
            end
            return cframeFromLookAt(a, b, nil)
        elseif argc == 3 then
            return identityCFrame(a, b, c)
        elseif argc == 12 then
            return newCFrameRaw(...)
        elseif argc == 7 then
            -- (x, y, z, qx, qy, qz, qw): build the rotation from the quaternion.
            local x, y, z, qx, qy, qz, qw = ...
            local n = math.sqrt(qx * qx + qy * qy + qz * qz + qw * qw)
            if n == 0 then
                return identityCFrame(x, y, z)
            end
            qx, qy, qz, qw = qx / n, qy / n, qz / n, qw / n
            return newCFrameRaw(x, y, z,
                1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qz * qw), 2 * (qx * qz + qy * qw),
                2 * (qx * qy + qz * qw), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qx * qw),
                2 * (qx * qz - qy * qw), 2 * (qy * qz + qx * qw), 1 - 2 * (qx * qx + qy * qy))
        end

        return identityCFrame(a or 0, b or 0, c or 0)
    end,

    lookAt = function(eye, target, up)
        return cframeFromLookAt(eye, target, up)
    end,

    -- From the direction itself: going through eye + direction would lose its low bits far
    -- from the origin.
    lookAlong = function(eye, direction, up)
        return cframeAlong(eye, direction, up)
    end,

    Angles = function(rx, ry, rz)
        local cx, sx = math.cos(rx), math.sin(rx)
        local cy, sy = math.cos(ry), math.sin(ry)
        local cz, sz = math.cos(rz), math.sin(rz)

        -- R = Rx * Ry * Rz, matching Roblox's CFrame.Angles ordering.
        return newCFrameRaw(0, 0, 0,
            cy * cz, -cy * sz, sy,
            sx * sy * cz + cx * sz, -sx * sy * sz + cx * cz, -sx * cy,
            -cx * sy * cz + sx * sz, cx * sy * sz + sx * cz, cx * cy)
    end,
}

CFrame.fromEulerAnglesXYZ = aliasOf(CFrame.Angles)
CFrame.identity = identityCFrame(0, 0, 0)

local function rotationFromEuler(rx, ry, rz, i, j, k)
    local rotations = {
        [0] = CFrame.Angles(rx, 0, 0),
        CFrame.Angles(0, ry, 0),
        CFrame.Angles(0, 0, rz),
    }
    return rotations[i] * rotations[j] * rotations[k]
end

function CFrame.fromEulerAngles(rx, ry, rz, order)
    if order == nil then
        return CFrame.Angles(rx, ry, rz)
    end
    return rotationFromEuler(rx, ry, rz, rotationOrder(order, "fromEulerAngles", 4))
end

function CFrame.fromEulerAnglesYXZ(rx, ry, rz)
    return rotationFromEuler(rx, ry, rz, 1, 0, 2)
end

CFrame.fromOrientation = aliasOf(CFrame.fromEulerAnglesYXZ)

function CFrame.fromMatrix(pos, vx, vy, vz)
    vz = vz or vx:Cross(vy).Unit
    return newCFrameRaw(pos.X, pos.Y, pos.Z,
        vx.X, vy.X, vz.X,
        vx.Y, vy.Y, vz.Y,
        vx.Z, vy.Z, vz.Z)
end

function CFrame.fromAxisAngle(axis, angle)
    return rotationAbout(axis.Unit, angle)
end

function CFrame.fromRotationBetweenVectors(from, to)
    from, to = from.Unit, to.Unit

    local axis = from:Cross(to)
    local sine, cosine = axis.Magnitude, from:Dot(to)

    if sine < 1e-12 then
        if cosine > 0 then
            return identityCFrame(0, 0, 0)
        end

        -- Opposite vectors: every half turn about a perpendicular axis is a shortest arc.
        axis = from:Cross(Vector3.xAxis)
        if axis.Magnitude < 1e-6 then
            axis = from:Cross(Vector3.yAxis)
        end
    end
    return rotationAbout(axis.Unit, math.atan2(sine, cosine))
end

-- ---------------------------------------------------------------------------
-- Color3
-- ---------------------------------------------------------------------------

local Color3Meta = { __type = "Color3" }

function Color3Meta.__index(self, key)
    if key == "r" then
        return self.R
    elseif key == "g" then
        return self.G
    elseif key == "b" then
        return self.B
    end

    local member = rawget(Color3Meta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of Color3", 2)
    end

    return member
end

sealFields(Color3Meta, { r = true, g = true, b = true })

local function newColor3(r, g, b)
    return sealed({ R = r or 0, G = g or 0, B = b or 0 }, Color3Meta)
end

function Color3Meta.__eq(a, b) return a.R == b.R and a.G == b.G and a.B == b.B end
function Color3Meta.__tostring(a) return string.format("%g, %g, %g", a.R, a.G, a.B) end

function Color3Meta.__add(a, b) return newColor3(a.R + b.R, a.G + b.G, a.B + b.B) end
function Color3Meta.__sub(a, b) return newColor3(a.R - b.R, a.G - b.G, a.B - b.B) end

function Color3Meta.__mul(a, b)
    if type(b) == "number" then
        return newColor3(a.R * b, a.G * b, a.B * b)
    elseif type(a) == "number" then
        return newColor3(a * b.R, a * b.G, a * b.B)
    end
    return newColor3(a.R * b.R, a.G * b.G, a.B * b.B)
end

function Color3Meta:Lerp(other, alpha)
    return newColor3(
        self.R + (other.R - self.R) * alpha,
        self.G + (other.G - self.G) * alpha,
        self.B + (other.B - self.B) * alpha
    )
end

Color3Meta.lerp = aliasOf(Color3Meta.Lerp)

-- WCAG 2.1's relative luminance and contrast ratio, which is what the page cites.
local function linearChannel(value)
    value = math.clamp(value, 0, 1)
    if value <= 0.04045 then
        return value / 12.92
    end
    return ((value + 0.055) / 1.055) ^ 2.4
end

function Color3Meta:GetLuminance()
    return 0.2126 * linearChannel(self.R) + 0.7152 * linearChannel(self.G) + 0.0722 * linearChannel(self.B)
end

function Color3Meta:GetContrastRatio(other)
    local a, b = self:GetLuminance(), other:GetLuminance()
    return (math.max(a, b) + 0.05) / (math.min(a, b) + 0.05)
end

function Color3Meta:GetContrastingColor(...)
    if select("#", ...) == 0 then
        return self:GetContrastingColor(newColor3(0, 0, 0), newColor3(1, 1, 1))
    end

    local best, bestRatio
    for index = 1, select("#", ...) do
        local candidate = select(index, ...)
        local ratio = self:GetContrastRatio(candidate)
        if best == nil or ratio > bestRatio then
            best, bestRatio = candidate, ratio
        end
    end
    return best
end

function Color3Meta:ToHex()
    local function channel(v)
        local n = math.clamp(math.floor(v * 255 + 0.5), 0, 255)
        -- Lowercase: measured in a Studio playtest, fromRGB(60, 110, 200):ToHex() is "3c6ec8".
        return string.format("%02x", n)
    end
    return channel(self.R) .. channel(self.G) .. channel(self.B)
end

Color3 = {
    new = newColor3,

    fromRGB = function(r, g, b)
        return newColor3((r or 0) / 255, (g or 0) / 255, (b or 0) / 255)
    end,

    fromHex = function(hex)
        hex = tostring(hex):gsub("^#", "")
        if #hex == 3 then
            -- Expand the shorthand form, where each digit is doubled.
            hex = hex:sub(1, 1):rep(2) .. hex:sub(2, 2):rep(2) .. hex:sub(3, 3):rep(2)
        end
        if #hex ~= 6 or hex:find("%X") then
            error("Color3.fromHex expects three or six hexadecimal digits, with or without a leading #", 2)
        end
        local r = tonumber(hex:sub(1, 2), 16)
        local g = tonumber(hex:sub(3, 4), 16)
        local b = tonumber(hex:sub(5, 6), 16)
        return newColor3(r / 255, g / 255, b / 255)
    end,
}

function Color3.fromHSV(h, s, v)
    if s <= 0 then
        return newColor3(v, v, v)
    end

    h = (h % 1) * 6
    local i = math.floor(h)
    local f = h - i
    local p = v * (1 - s)
    local q = v * (1 - s * f)
    local t = v * (1 - s * (1 - f))

    if i == 0 then return newColor3(v, t, p)
    elseif i == 1 then return newColor3(q, v, p)
    elseif i == 2 then return newColor3(p, v, t)
    elseif i == 3 then return newColor3(p, q, v)
    elseif i == 4 then return newColor3(t, p, v)
    else return newColor3(v, p, q) end
end

Color3.toHSV = function(color)
    local r, g, b = color.R, color.G, color.B
    local max, min = math.max(r, g, b), math.min(r, g, b)
    local delta = max - min

    local h = 0
    if delta > 0 then
        if max == r then
            h = ((g - b) / delta) % 6
        elseif max == g then
            h = (b - r) / delta + 2
        else
            h = (r - g) / delta + 4
        end
        h = h / 6
    end

    local s = max == 0 and 0 or delta / max
    return h, s, max
end

Color3Meta.ToHSV = function(self) return Color3.toHSV(self) end

-- ---------------------------------------------------------------------------
-- UDim and UDim2
-- ---------------------------------------------------------------------------

local UDimMeta = { __type = "UDim" }

-- A function rather than `UDimMeta.__index = UDimMeta`, which answered an unknown member
-- with nil. UDim has no aliases and no derived properties, so this is the whole of it.
function UDimMeta.__index(_, key)
    local member = rawget(UDimMeta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of UDim", 2)
    end

    return member
end

sealFields(UDimMeta, {})

-- Offset is "stored as an integer". The page does not say how a fraction becomes one;
-- toward zero is what Roblox documents wherever it does say.
local function newUDim(scale, offset)
    return sealed({ Scale = scale or 0, Offset = truncate(offset or 0) }, UDimMeta)
end

function UDimMeta.__add(a, b) return newUDim(a.Scale + b.Scale, a.Offset + b.Offset) end
function UDimMeta.__sub(a, b) return newUDim(a.Scale - b.Scale, a.Offset - b.Offset) end
function UDimMeta.__unm(a) return newUDim(-a.Scale, -a.Offset) end
function UDimMeta.__eq(a, b) return a.Scale == b.Scale and a.Offset == b.Offset end
function UDimMeta.__tostring(a) return string.format("%g, %d", a.Scale, a.Offset) end

UDim = { new = newUDim }

local UDim2Meta = { __type = "UDim2" }

function UDim2Meta.__index(self, key)
    if key == "Width" then
        return self.X
    elseif key == "Height" then
        return self.Y
    end

    local member = rawget(UDim2Meta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of UDim2", 2)
    end

    return member
end

sealFields(UDim2Meta, { Width = true, Height = true })

local function newUDim2(xs, xo, ys, yo)
    -- Accept both UDim2.new(xScale, xOffset, yScale, yOffset) and UDim2.new(xUDim, yUDim).
    if type(xs) == "table" and type(xo) == "table" then
        return sealed({ X = xs, Y = xo }, UDim2Meta)
    end
    return sealed({ X = newUDim(xs, xo), Y = newUDim(ys, yo) }, UDim2Meta)
end

function UDim2Meta.__add(a, b) return sealed({ X = a.X + b.X, Y = a.Y + b.Y }, UDim2Meta) end
function UDim2Meta.__sub(a, b) return sealed({ X = a.X - b.X, Y = a.Y - b.Y }, UDim2Meta) end
function UDim2Meta.__unm(a) return sealed({ X = -a.X, Y = -a.Y }, UDim2Meta) end
function UDim2Meta.__eq(a, b) return a.X == b.X and a.Y == b.Y end

function UDim2Meta.__tostring(a)
    return string.format("{%g, %d}, {%g, %d}", a.X.Scale, a.X.Offset, a.Y.Scale, a.Y.Offset)
end

function UDim2Meta:Lerp(other, alpha)
    return newUDim2(
        self.X.Scale + (other.X.Scale - self.X.Scale) * alpha,
        math.floor(self.X.Offset + (other.X.Offset - self.X.Offset) * alpha + 0.5),
        self.Y.Scale + (other.Y.Scale - self.Y.Scale) * alpha,
        math.floor(self.Y.Offset + (other.Y.Offset - self.Y.Offset) * alpha + 0.5)
    )
end

UDim2Meta.lerp = aliasOf(UDim2Meta.Lerp)

UDim2 = {
    new = newUDim2,
    fromScale = function(x, y) return newUDim2(x, 0, y, 0) end,
    fromOffset = function(x, y) return newUDim2(0, x, 0, y) end,
}

local Path2DControlPointMeta = { __type = "Path2DControlPoint" }
Path2DControlPointMeta.__index = Path2DControlPointMeta

-- A Path2D control point: a position and its two bezier tangents, all UDim2. Roblox's
-- page documents three overloads and three properties, and is silent on everything
-- else - no defaults, no read-only marking, no operators. The decisions taken here:
--
--   * An omitted argument becomes UDim2.new(), not nil. Roblox's no-argument overload
--     has to produce a usable point, and a nil tangent would make the first arithmetic
--     on it fail somewhere unrelated.
--   * __eq compares all three, because every other value type in this file does and a
--     control point with no identity would be the odd one out.
--   * The fields are writable, like every other value type here. Roblox's are not, but
--     the page does not say so and guessing a restriction is worse than guessing its
--     absence: a wrongly-frozen field raises on a line that works in Roblox.
--   * An argument that is passed must be a UDim2, nil included: `new(nil)` is an argument
--     error in a client, which counts arguments as a C function does, and Luraph's
--     anti-tamper calls exactly that and reads the text.
local function newPath2DControlPoint(...)
    local position, leftTangent, rightTangent = ...
    for index = 1, math.min(select("#", ...), 3) do
        local value = select(index, ...)
        if host.typeOf(value) ~= "UDim2" then
            error(string.format("invalid argument #%d to 'new' (UDim2 expected, got %s)",
                index, host.typeOf(value)), 2)
        end
    end

    local zero = newUDim2(0, 0, 0, 0)

    return setmetatable({
        Position = position or zero,
        LeftTangent = leftTangent or zero,
        RightTangent = rightTangent or zero,
    }, Path2DControlPointMeta)
end

function Path2DControlPointMeta.__eq(a, b)
    return a.Position == b.Position
        and a.LeftTangent == b.LeftTangent
        and a.RightTangent == b.RightTangent
end

function Path2DControlPointMeta.__tostring(p)
    return string.format("{%s}, {%s}, {%s}",
        tostring(p.Position), tostring(p.LeftTangent), tostring(p.RightTangent))
end

local Path2DControlPoint = { new = newPath2DControlPoint }

-- ---------------------------------------------------------------------------
-- Misc value types
-- ---------------------------------------------------------------------------

local RayMeta = { __type = "Ray" }

local function newRay(origin, direction)
    return setmetatable({
        Origin = origin or Vector3.zero,
        Direction = direction or Vector3.zero,
    }, RayMeta)
end

function RayMeta.__index(self, key)
    if key == "Unit" or key == "unit" then
        return newRay(self.Origin, self.Direction.Unit)
    end
    return rawget(RayMeta, key)
end

function RayMeta.__eq(a, b) return a.Origin == b.Origin and a.Direction == b.Direction end
function RayMeta.__tostring(r) return tostring(r.Origin) .. " -> " .. tostring(r.Direction) end

local Ray = { new = newRay }

function RayMeta:ClosestPoint(point)
    local d = self.Direction.Unit
    local t = (point - self.Origin):Dot(d)
    -- Written so that a ray with no direction, whose t is nan, answers its origin too.
    if not (t > 0) then
        return self.Origin
    end
    return self.Origin + d * t
end

function RayMeta:Distance(point)
    return (self:ClosestPoint(point) - point).Magnitude
end

-- These hold components, read raw by the managed side, which a metatable does not change.
-- Equality on the two sequences is documented: equal keypoints. On the other three the pages
-- are silent, and they follow every other value type here.
local NumberRangeMeta = { __type = "NumberRange" }
local NumberSequenceKeypointMeta = { __type = "NumberSequenceKeypoint" }
local NumberSequenceMeta = { __type = "NumberSequence" }
local ColorSequenceKeypointMeta = { __type = "ColorSequenceKeypoint" }
local ColorSequenceMeta = { __type = "ColorSequence" }

function NumberRangeMeta.__eq(a, b) return a.Min == b.Min and a.Max == b.Max end

function NumberSequenceKeypointMeta.__eq(a, b)
    return a.Time == b.Time and a.Value == b.Value and a.Envelope == b.Envelope
end

function ColorSequenceKeypointMeta.__eq(a, b) return a.Time == b.Time and a.Value == b.Value end

local function sameKeypoints(a, b)
    if #a.Keypoints ~= #b.Keypoints then
        return false
    end
    for index, keypoint in ipairs(a.Keypoints) do
        if keypoint ~= b.Keypoints[index] then
            return false
        end
    end
    return true
end

NumberSequenceMeta.__eq = sameKeypoints
ColorSequenceMeta.__eq = sameKeypoints

local NumberRange = {
    new = function(min, max)
        min = numberArgument(min, 1, "new")
        max = max == nil and min or numberArgument(max, 2, "new")
        if min > max then
            error(string.format("NumberRange.new: the minimum (%g) must be less than or equal to the maximum (%g)", min, max), 2)
        end
        -- Documented as 32-bit floats, which is what a vector's components are.
        return setmetatable({ Min = createVector(min, 0, 0).X, Max = createVector(max, 0, 0).X }, NumberRangeMeta)
    end,
}

-- The four rules both sequence pages state for the array constructor. Copied, because a
-- sequence sharing the script's own table could be edited out of them afterwards.
local function checkedKeypoints(typeName, keypointMeta, keypoints)
    local count = #keypoints
    if count < 2 or count > 20 then
        error(string.format("%s.new: expected between 2 and 20 keypoints, got %d", typeName, count), 3)
    end

    for index = 1, count do
        local keypoint = keypoints[index]
        if type(keypoint) ~= "table" or host.typeOf(keypoint) ~= keypointMeta.__type then
            error(string.format("%s.new: keypoint %d is a %s, not a %sKeypoint",
                typeName, index, host.typeOf(keypoint), typeName), 3)
        elseif index > 1 and keypoint.Time < keypoints[index - 1].Time then
            error(string.format("%s.new: keypoints must be in order of time, and keypoint %d is earlier than the one before it",
                typeName, index), 3)
        end
    end

    if keypoints[1].Time ~= 0 or keypoints[count].Time ~= 1 then
        error(string.format("%s.new: the first keypoint must be at time 0 and the last at time 1", typeName), 3)
    end
    return table.move(keypoints, 1, count, 1, table.create(count))
end

local NumberSequenceKeypoint = {
    new = function(time, value, envelope)
        return setmetatable(
            { Time = time, Value = value, Envelope = envelope or 0 },
            NumberSequenceKeypointMeta
        )
    end,
}

local NumberSequence = {
    new = function(a, b)
        if type(a) == "table" then
            return setmetatable(
                { Keypoints = checkedKeypoints("NumberSequence", NumberSequenceKeypointMeta, a) },
                NumberSequenceMeta
            )
        end
        return setmetatable({
            Keypoints = {
                NumberSequenceKeypoint.new(0, a),
                NumberSequenceKeypoint.new(1, b or a),
            },
        }, NumberSequenceMeta)
    end,
}

local ColorSequenceKeypoint = {
    new = function(time, value)
        return setmetatable({ Time = time, Value = value }, ColorSequenceKeypointMeta)
    end,
}

local ColorSequence = {
    new = function(a, b)
        -- A Color3 is a table too, so the array overload is told apart by the metatable.
        if type(a) == "table" and host.typeOf(a) ~= "Color3" then
            local keypoints = host.typeOf(a) == "ColorSequence" and a.Keypoints or a
            return setmetatable(
                { Keypoints = checkedKeypoints("ColorSequence", ColorSequenceKeypointMeta, keypoints) },
                ColorSequenceMeta
            )
        end
        return setmetatable({
            Keypoints = {
                ColorSequenceKeypoint.new(0, a),
                ColorSequenceKeypoint.new(1, b or a),
            },
        }, ColorSequenceMeta)
    end,
}

local Region3Meta = { __type = "Region3" }

function Region3Meta.__index(_, key)
    local member = rawget(Region3Meta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of Region3", 2)
    end

    return member
end

sealFields(Region3Meta, {})

function Region3Meta.__eq(a, b) return a.CFrame == b.CFrame and a.Size == b.Size end

local Region3 = {
    new = function(min, max)
        min, max = min or Vector3.zero, max or Vector3.zero
        return sealed({
            CFrame = CFrame.new((min + max) * 0.5),
            Size = max - min,
        }, Region3Meta)
    end,
}

-- A bound already on the grid stays there: 0.3 / 0.1 is a hair under 3, and flooring that
-- would grow the region by a whole cell over a rounding error. The room is for a Vector3's
-- single precision: its 0.3 is a hair over.
local function snapToGrid(value, resolution, round)
    local cells = value / resolution
    local nearest = math.round(cells)
    if math.abs(cells - nearest) <= 1e-6 * math.max(1, math.abs(cells)) then
        return nearest * resolution
    end
    return round(cells) * resolution
end

function Region3Meta:ExpandToGrid(resolution)
    if not (numberArgument(resolution, 1, "ExpandToGrid") > 0) then
        error("Region3:ExpandToGrid: the resolution must be a positive number", 2)
    end

    local centre, half = self.CFrame.Position, self.Size * 0.5
    local min, max = {}, {}
    for _, axis in ipairs({ "X", "Y", "Z" }) do
        -- Outward either way. A region with a negative size keeps it, because expanding one
        -- must never make it smaller.
        local reversed = half[axis] < 0
        min[axis] = snapToGrid(centre[axis] - half[axis], resolution, reversed and math.ceil or math.floor)
        max[axis] = snapToGrid(centre[axis] + half[axis], resolution, reversed and math.floor or math.ceil)
    end
    return Region3.new(newVector3(min.X, min.Y, min.Z), newVector3(max.X, max.Y, max.Z))
end

-- ---------------------------------------------------------------------------
-- Rect
-- ---------------------------------------------------------------------------

local RectMeta = { __type = "Rect" }

-- Width and Height are derived rather than stored, for the same reason Vector3's
-- Magnitude is: storing them would go stale if Min or Max were written.
function RectMeta.__index(self, key)
    if key == "Width" then
        return self.Max.X - self.Min.X
    elseif key == "Height" then
        return self.Max.Y - self.Min.Y
    end
    return rawget(RectMeta, key)
end

function RectMeta.__eq(a, b) return a.Min == b.Min and a.Max == b.Max end

function RectMeta.__tostring(r)
    return string.format("%g, %g, %g, %g", r.Min.X, r.Min.Y, r.Max.X, r.Max.Y)
end

local Rect = {
    -- Three overloads, as Roblox documents: nothing, two Vector2s, or four numbers.
    new = function(a, b, c, d)
        if a == nil then
            return setmetatable({ Min = newVector2(0, 0), Max = newVector2(0, 0) }, RectMeta)
        end

        if type(a) == "table" then
            a, b, c, d = a.X, a.Y, b.X, b.Y
        end

        -- Any two opposite corners name the same rectangle.
        local first, second = newVector2(a, b), newVector2(c, d)
        return setmetatable({ Min = first:Min(second), Max = first:Max(second) }, RectMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- Vector3int16
-- ---------------------------------------------------------------------------

local Vector3int16Meta = { __type = "Vector3int16" }

-- Rounded down, then wrapped: Roblox documents 32768 coming back as -32768.
local function toInt16(n)
    return (math.floor(n) + 32768) % 65536 - 32768
end

local function newVector3int16(x, y, z)
    return setmetatable(
        { X = toInt16(x or 0), Y = toInt16(y or 0), Z = toInt16(z or 0) }, Vector3int16Meta)
end

function Vector3int16Meta.__index(self, key)
    -- The lowercase members are deprecated in Roblox and still present.
    if key == "x" then
        return self.X
    elseif key == "y" then
        return self.Y
    elseif key == "z" then
        return self.Z
    end
    return rawget(Vector3int16Meta, key)
end

function Vector3int16Meta.__add(a, b) return newVector3int16(a.X + b.X, a.Y + b.Y, a.Z + b.Z) end
function Vector3int16Meta.__sub(a, b) return newVector3int16(a.X - b.X, a.Y - b.Y, a.Z - b.Z) end
function Vector3int16Meta.__unm(a) return newVector3int16(-a.X, -a.Y, -a.Z) end
function Vector3int16Meta.__eq(a, b) return a.X == b.X and a.Y == b.Y and a.Z == b.Z end
function Vector3int16Meta.__tostring(v) return string.format("%d, %d, %d", v.X, v.Y, v.Z) end

function Vector3int16Meta.__mul(a, b)
    if type(a) == "number" then
        a, b = b, a
    end
    if type(b) == "number" then
        return newVector3int16(a.X * b, a.Y * b, a.Z * b)
    end
    return newVector3int16(a.X * b.X, a.Y * b.Y, a.Z * b.Z)
end

-- The two divisions round differently, and Roblox documents both: by a vector rounds
-- down, by a number rounds toward zero.
function Vector3int16Meta.__div(a, b)
    if type(b) == "number" then
        return newVector3int16((math.modf(a.X / b)), (math.modf(a.Y / b)), (math.modf(a.Z / b)))
    end
    return newVector3int16(a.X / b.X, a.Y / b.Y, a.Z / b.Z)
end

local Vector3int16 = { new = newVector3int16 }

-- ---------------------------------------------------------------------------
-- Axes and Faces
-- ---------------------------------------------------------------------------
--
-- Both are sets of booleans built from a tuple of EnumItems, and both carry the six face
-- names. Axes carries X, Y and Z as well, and the two namings describe the same set: the
-- Top and Bottom faces are the Y axis, Left and Right the X, Front and Back the Z. That
-- is why Axes.new accepts Enum.NormalId items too - a face names an axis.

local AxesMeta = { __type = "Axes" }
AxesMeta.__index = AxesMeta

local FacesMeta = { __type = "Faces" }
FacesMeta.__index = FacesMeta

local FaceToAxis = {
    Right = "X", Left = "X",
    Top = "Y", Bottom = "Y",
    Back = "Z", Front = "Z",
}

function AxesMeta.__eq(a, b)
    return a.X == b.X and a.Y == b.Y and a.Z == b.Z
end

function AxesMeta.__tostring(a)
    local parts = {}
    for _, axis in ipairs({ "X", "Y", "Z" }) do
        if a[axis] then table.insert(parts, axis) end
    end
    return table.concat(parts, ", ")
end

function FacesMeta.__eq(a, b)
    for face in pairs(FaceToAxis) do
        if a[face] ~= b[face] then return false end
    end
    return true
end

function FacesMeta.__tostring(f)
    local parts = {}
    for _, face in ipairs({ "Top", "Bottom", "Left", "Right", "Back", "Front" }) do
        if f[face] then table.insert(parts, face) end
    end
    return table.concat(parts, ", ")
end

local Axes = {
    new = function(...)
        local set = { X = false, Y = false, Z = false }

        for index = 1, select("#", ...) do
            local item = select(index, ...)

            local enumName = enumNameOf(item)

            if enumName == nil then
                error("Axes.new expects Enum.Axis or Enum.NormalId items", 2)
            elseif enumName == "Axis" then
                set[item.Name] = true
            elseif enumName == "NormalId" then
                set[FaceToAxis[item.Name]] = true
            else
                error("Axes.new cannot take an Enum." .. enumName .. " item", 2)
            end
        end

        -- The faces follow from the axes rather than being set independently: an Axes
        -- with X true has both its Left and its Right face.
        for face, axis in pairs(FaceToAxis) do
            set[face] = set[axis]
        end

        return setmetatable(set, AxesMeta)
    end,
}

local Faces = {
    new = function(...)
        local set = {
            Top = false, Bottom = false, Left = false,
            Right = false, Back = false, Front = false,
        }

        for index = 1, select("#", ...) do
            local item = select(index, ...)

            -- "Passing values that are not a Enum.NormalId will do nothing; they are ignored
            -- silently." The Axes page says no such thing, so Axes.new still raises.
            if isEnumItem(item, "NormalId") then
                set[item.Name] = true
            end
        end

        return setmetatable(set, FacesMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- Font
-- ---------------------------------------------------------------------------
--
-- Family is a content string, which is what the reflection database records for every
-- FontFace default. Bold is the weight seen another way: true from SemiBold up, and writing
-- it sets the weight to Bold or Regular.

local FontMeta = { __type = "Font" }

function FontMeta.__index(self, key)
    if key == "Bold" then
        return rawget(self, "Weight").Value >= 600
    end
    return rawget(FontMeta, key)
end

function FontMeta.__newindex(self, key, value)
    if key == "Bold" then
        self.Weight = value and Enum.FontWeight.Bold or Enum.FontWeight.Regular
    else
        rawset(self, key, value)
    end
end

function FontMeta.__eq(a, b)
    return a.Family == b.Family and a.Weight == b.Weight and a.Style == b.Style
end

function FontMeta.__tostring(f)
    return string.format("Font(%s, %s, %s)", f.Family, tostring(f.Weight), tostring(f.Style))
end

local function newFont(family, weight, style)
    return setmetatable({
        Family = family,
        Weight = weight or Enum.FontWeight.Regular,
        Style = style or Enum.FontStyle.Normal,
    }, FontMeta)
end

local function newNamedFont(name, weight, style)
    return newFont("rbxasset://fonts/families/" .. name .. ".json", weight, style)
end

-- Enum.Font to family, from the table on Roblox's Font page.
local FontFamilies = {
    AmaticSC = "AmaticSC", Antique = "RomanAntique", Arcade = "PressStart2P", Arimo = "Arimo",
    ArimoBold = "Arimo", Bangers = "Bangers", Bodoni = "AccanthisADFStd",
    BuilderSans = "BuilderSans", BuilderSansMedium = "BuilderSans",
    BuilderSansBold = "BuilderSans", BuilderSansExtraBold = "BuilderSans",
    Cartoon = "ComicNeueAngular", Code = "Inconsolata", Creepster = "Creepster",
    DenkOne = "DenkOne", Fantasy = "Balthazar", Fondamento = "Fondamento",
    FredokaOne = "FredokaOne", Garamond = "Guru", GrenzeGotisch = "GrenzeGotisch",
    Highway = "HighwayGothic", IndieFlower = "IndieFlower", JosefinSans = "JosefinSans",
    Jura = "Jura", Kalam = "Kalam", Legacy = "LegacyArial", LuckiestGuy = "LuckiestGuy",
    Merriweather = "Merriweather", Michroma = "Michroma", Nunito = "Nunito", Oswald = "Oswald",
    PatrickHand = "PatrickHand", PermanentMarker = "PermanentMarker", Roboto = "Roboto",
    RobotoCondensed = "RobotoCondensed", RobotoMono = "RobotoMono", Sarpanch = "Sarpanch",
    SciFi = "Zekton", SourceSans = "SourceSansPro", SourceSansBold = "SourceSansPro",
    SourceSansItalic = "SourceSansPro", SourceSansLight = "SourceSansPro",
    SourceSansSemibold = "SourceSansPro", SpecialElite = "SpecialElite",
    TitilliumWeb = "TitilliumWeb", Ubuntu = "Ubuntu",
}

-- The table gives families only. These seven carry a weight in their own name, each one an
-- item of Enum.FontWeight, and one a style; everything else is Regular and Normal.
local FontWeights = {
    ArimoBold = "Bold", BuilderSansMedium = "Medium", BuilderSansBold = "Bold",
    BuilderSansExtraBold = "ExtraBold", SourceSansBold = "Bold", SourceSansLight = "Light",
    SourceSansSemibold = "SemiBold",
}

local Font = {
    new = newFont,
    fromName = function(name, weight, style)
        if type(name) ~= "string" or not name:find("^[%w_%-]+$") then
            error("Font.fromName: a name can only contain letters, digits, _ and -", 2)
        end
        return newNamedFont(name, weight, style)
    end,
    fromId = function(id, weight, style)
        return newFont("rbxassetid://" .. tostring(id), weight, style)
    end,
    fromEnum = function(font)
        if not isEnumItem(font, "Font") then
            error(string.format("invalid argument #1 to 'fromEnum' (Enum.Font item expected, got %s)",
                host.typeOf(font)), 2)
        elseif font.Name == "Unknown" then
            error("Font.fromEnum cannot make a font from Enum.Font.Unknown", 2)
        end

        local family = FontFamilies[font.Name]
        if not family then
            error(string.format(
                "Font.fromEnum is not implemented for %s: Roblox's table of Enum.Font families " ..
                "does not list it. Font.new with a family content string works.",
                tostring(font)), 2)
        end

        return newNamedFont(
            family,
            Enum.FontWeight[FontWeights[font.Name] or "Regular"],
            font.Name == "SourceSansItalic" and Enum.FontStyle.Italic or Enum.FontStyle.Normal)
    end,
}

-- ---------------------------------------------------------------------------
-- PhysicalProperties
-- ---------------------------------------------------------------------------

local PhysicalPropertiesMeta = { __type = "PhysicalProperties" }
PhysicalPropertiesMeta.__index = PhysicalPropertiesMeta
sealFields(PhysicalPropertiesMeta, {})

function PhysicalPropertiesMeta.__eq(a, b)
    return a.Density == b.Density
        and a.Friction == b.Friction
        and a.Elasticity == b.Elasticity
        and a.FrictionWeight == b.FrictionWeight
        and a.ElasticityWeight == b.ElasticityWeight
        and a.AcousticAbsorption == b.AcousticAbsorption
end

function PhysicalPropertiesMeta.__tostring(p)
    return string.format(
        "%g, %g, %g, %g, %g",
        p.Density, p.Friction, p.Elasticity, p.FrictionWeight, p.ElasticityWeight)
end

local PhysicalProperties = {
    new = function(a, friction, elasticity, frictionWeight, elasticityWeight, acousticAbsorption)
        if isEnumItem(a, "Material") then
            local density, bounce, bounceWeight, grip, gripWeight = host.materialPhysics(a.Name)

            if density == nil then
                error(string.format(
                    "PhysicalProperties.new is not implemented for %s: Roblox's table of material " ..
                    "physics does not list it. The numeric constructors work.", tostring(a)), 2)
            end

            a, friction, elasticity, frictionWeight, elasticityWeight =
                density, grip, bounce, gripWeight, bounceWeight
        end

        a = numberArgument(a, 1, "new")
        friction = numberArgument(friction, 2, "new")
        elasticity = numberArgument(elasticity, 3, "new")

        return sealed({
            Density = math.clamp(a, 0.0001, 100),
            Friction = math.clamp(friction, 0, 2),
            Elasticity = math.clamp(elasticity, 0, 1),
            FrictionWeight = math.clamp(frictionWeight or 1, 0, 100),
            ElasticityWeight = math.clamp(elasticityWeight or 1, 0, 100),
            AcousticAbsorption = math.clamp(acousticAbsorption or 1, 0, 1),
        }, PhysicalPropertiesMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- TweenInfo
-- ---------------------------------------------------------------------------
--
-- The defaults are read from the Enum global at call time rather than captured here,
-- because the enums are installed by the managed side after this module runs. Roblox's
-- own defaults, in its own order: 1 second, Quad, Out, no repeats, no reverse, no delay.

local TweenInfoMeta = { __type = "TweenInfo" }

function TweenInfoMeta.__index(self, key)
    error(key .. " is not a valid member of TweenInfo", 2)
end

function TweenInfoMeta.__tostring(info)
    return string.format("%g", info.Time)
end

local TweenInfo = {
    new = function(time, easingStyle, easingDirection, repeatCount, reverses, delayTime)
        easingStyle = easingStyle or Enum.EasingStyle.Quad
        easingDirection = easingDirection or Enum.EasingDirection.Out

        -- Roblox raises for these two: they need control points or physical parameters
        -- that TweenInfo.new has nowhere to take.
        if easingStyle.Name == "Bezier" or easingStyle.Name == "Spring" then
            error("Unable to create TweenInfo with EasingStyle " .. easingStyle.Name, 2)
        end

        -- Frozen rather than guarded with __newindex, which a present field never
        -- reaches: Roblox's TweenInfo "cannot be written to after its creation", and a
        -- readonly table is how Luau itself says that.
        return sealed({
            Time = time or 1,
            EasingStyle = easingStyle,
            EasingDirection = easingDirection,
            RepeatCount = repeatCount or 0,
            Reverses = reverses or false,
            DelayTime = delayTime or 0,
        }, TweenInfoMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- Random
-- ---------------------------------------------------------------------------
--
-- PCG32, as Luau's own math.random is: the multiplier 6364136223846793005, the increment
-- 105, XSH-RR output, seeded by stepping from zero, adding the seed and stepping again.
-- NextNumber is Luau's double from two draws (low word first, scaled by 2^-64) and
-- NextInteger its range reduction, `min + (span * draw) >> 32`. That is Roblox's Random:
-- Luraph's anti-tamper carries seventeen values a client gives for Random.new(177465824)
-- and its clones, and this reproduces every one. Roblox's page names no algorithm.
--
-- The state is 64 bits, which a double cannot hold, so it is two 32-bit words, and the
-- multiply is done in 16-bit pieces, every partial product of which is exact.

local RandomMeta = { __type = "Random" }
RandomMeta.__index = RandomMeta

local TWO32 = 2 ^ 32
local MAX_SEED = 2 ^ 53 - 1

-- One PCG32 step: the output of the current state, then the state advanced.
local function nextUint32(random)
    local hi, lo = random._hi, random._lo

    local xlo = bit32.bxor(bit32.bor(bit32.rshift(lo, 18), bit32.lshift(hi, 14)), lo)
    local xhi = bit32.bxor(bit32.rshift(hi, 18), hi)
    local output = bit32.rrotate(bit32.bor(bit32.rshift(xlo, 27), bit32.lshift(xhi, 5)), bit32.rshift(hi, 27))

    -- state * 0x5851F42D4C957F2D + 105, mod 2^64.
    local a0, a1, a2, a3 = lo % 65536, lo // 65536, hi % 65536, hi // 65536
    local r0 = a0 * 0x7F2D + 105
    local r1 = a0 * 0x4C95 + a1 * 0x7F2D + r0 // 65536
    local r2 = a0 * 0xF42D + a1 * 0x4C95 + a2 * 0x7F2D + r1 // 65536
    local r3 = a0 * 0x5851 + a1 * 0xF42D + a2 * 0x4C95 + a3 * 0x7F2D + r2 // 65536
    random._lo = r0 % 65536 + r1 % 65536 * 65536
    random._hi = r2 % 65536 + r3 % 65536 * 65536

    return output
end

-- Luau's math.random(): ldexp(double(low | high << 32), -64). The addition rounds as the
-- conversion of the 64-bit integer does, to the nearest double.
local function nextFraction(random)
    local low = nextUint32(random)
    return (low + nextUint32(random) * TWO32) * 2 ^ -64
end

local function newRandom(seedLow, seedHigh)
    local random = { _hi = 0, _lo = 0 }
    nextUint32(random)

    local lo = random._lo + seedLow
    random._lo = lo % TWO32
    random._hi = (random._hi + seedHigh + lo // TWO32) % TWO32
    nextUint32(random)

    return setmetatable(random, RandomMeta)
end

local Random = {
    -- The page says a seed is rounded down in one sentence and truncated toward zero in the
    -- next. They differ only for a negative fraction; the second is the parameter's own
    -- description and is what NextInteger does with its arguments. A negative seed is its
    -- two's complement, as a C++ int64 converted to the uint64 the generator adds.
    new = function(seed)
        if seed == nil then
            seed = host.entropy()
        else
            seed = truncate(numberArgument(seed, 1, "new"))
            if not (math.abs(seed) <= MAX_SEED) then
                seed = 0
            end
        end

        local magnitude = math.abs(seed)
        local low, high = magnitude % TWO32, magnitude // TWO32
        if seed < 0 then
            low, high = (TWO32 - low) % TWO32, (TWO32 - high - (low == 0 and 0 or 1)) % TWO32
        end

        return newRandom(low, high)
    end,
}

function RandomMeta:NextNumber(min, max)
    local fraction = nextFraction(self)
    if min == nil and max == nil then
        return fraction
    end
    min, max = numberArgument(min, 1, "NextNumber"), numberArgument(max, 2, "NextNumber")
    return min + fraction * (max - min)
end

function RandomMeta:NextInteger(min, max)
    min, max = truncate(numberArgument(min, 1, "NextInteger")), truncate(numberArgument(max, 2, "NextInteger"))
    if not (math.abs(min) <= MAX_SEED and math.abs(max) <= MAX_SEED) then
        error("Random:NextInteger: the range must be within 2^53 of zero", 2)
    end
    if min > max then
        min, max = max, min
    end

    local span = max - min + 1
    if span > TWO32 then
        -- Wider than one 32-bit draw, which Luau's reduction cannot cover: uniform to a
        -- double's precision instead. Not measured against a client.
        return min + math.floor(nextFraction(self) * span)
    end

    -- (span * draw) >> 32, exactly: span * draw can pass 2^53, its two halves cannot.
    local draw = nextUint32(self)
    local high = span * (draw // 65536)
    local low = span * (draw % 65536)
    return min + (high + low // 65536) // 65536
end

function RandomMeta:NextUnitVector()
    -- Uniform on the sphere: z uniform in [-1,1], angle uniform in [0,2pi).
    local z = self:NextNumber() * 2 - 1
    local a = self:NextNumber() * math.pi * 2
    local r = math.sqrt(1 - z * z)
    return newVector3(r * math.cos(a), r * math.sin(a), z)
end

-- Fisher-Yates with one NextInteger per element after the first, which the page guarantees
-- for a table of a given size. The holes are looked for before anything moves.
function RandomMeta:Shuffle(tb)
    if type(tb) ~= "table" then
        error(string.format("invalid argument #1 to 'Shuffle' (table expected, got %s)", host.typeOf(tb)), 2)
    end

    local count = rawlen(tb)
    for index = 1, count do
        if rawget(tb, index) == nil then
            error(string.format("Random:Shuffle: the array has a nil hole at index %d", index), 2)
        end
    end

    for index = count, 2, -1 do
        local other = self:NextInteger(1, index)
        local value = rawget(tb, index)
        rawset(tb, index, rawget(tb, other))
        rawset(tb, other, value)
    end
end

function RandomMeta:Clone()
    return setmetatable({ _hi = self._hi, _lo = self._lo }, RandomMeta)
end

-- ---------------------------------------------------------------------------
-- BrickColor
-- ---------------------------------------------------------------------------
--
-- Generated from the table on Roblox's BrickColor page, which the reflection database does
-- not carry: number, name, red, green, blue and, for the 128 colours in the Studio picker,
-- the palette index.

local BrickColorRows = {
    { 1, "White", 242, 243, 243, 87 },
    { 2, "Grey", 161, 165, 162 },
    { 3, "Light yellow", 249, 233, 153 },
    { 5, "Brick yellow", 215, 197, 154, 109 },
    { 6, "Light green (Mint)", 194, 218, 184 },
    { 9, "Light reddish violet", 232, 186, 200, 88 },
    { 11, "Pastel Blue", 128, 187, 219, 51 },
    { 12, "Light orange brown", 203, 132, 66 },
    { 18, "Nougat", 204, 142, 105, 110 },
    { 21, "Bright red", 196, 40, 28, 68 },
    { 22, "Med. reddish violet", 196, 112, 160 },
    { 23, "Bright blue", 13, 105, 172, 21 },
    { 24, "Bright yellow", 245, 205, 48, 71 },
    { 25, "Earth orange", 98, 71, 50 },
    { 26, "Black", 27, 42, 53, 3 },
    { 27, "Dark grey", 109, 110, 108 },
    { 28, "Dark green", 40, 127, 71, 8 },
    { 29, "Medium green", 161, 196, 140, 59 },
    { 36, "Lig. Yellowich orange", 243, 207, 155 },
    { 37, "Bright green", 75, 151, 75, 25 },
    { 38, "Dark orange", 160, 95, 53, 119 },
    { 39, "Light bluish violet", 193, 202, 222 },
    { 40, "Transparent", 236, 236, 236 },
    { 41, "Tr. Red", 205, 84, 75 },
    { 42, "Tr. Lg blue", 193, 223, 240 },
    { 43, "Tr. Blue", 123, 182, 232 },
    { 44, "Tr. Yellow", 247, 241, 141 },
    { 45, "Light blue", 180, 210, 228, 63 },
    { 47, "Tr. Flu. Reddish orange", 217, 133, 108 },
    { 48, "Tr. Green", 132, 182, 141 },
    { 49, "Tr. Flu. Green", 248, 241, 132 },
    { 50, "Phosph. White", 236, 232, 222 },
    { 100, "Light red", 238, 196, 182 },
    { 101, "Medium red", 218, 134, 122, 101 },
    { 102, "Medium blue", 110, 153, 202, 20 },
    { 103, "Light grey", 199, 193, 183 },
    { 104, "Bright violet", 107, 50, 124, 44 },
    { 105, "Br. yellowish orange", 226, 155, 64, 94 },
    { 106, "Bright orange", 218, 133, 65, 83 },
    { 107, "Bright bluish green", 0, 143, 156, 2 },
    { 108, "Earth yellow", 104, 92, 67 },
    { 110, "Bright bluish violet", 67, 84, 147 },
    { 111, "Tr. Brown", 191, 183, 177 },
    { 112, "Medium bluish violet", 104, 116, 172 },
    { 113, "Tr. Medi. reddish violet", 229, 173, 200 },
    { 115, "Med. yellowish green", 199, 210, 60 },
    { 116, "Med. bluish green", 85, 165, 175 },
    { 118, "Light bluish green", 183, 215, 213 },
    { 119, "Br. yellowish green", 164, 189, 71, 46 },
    { 120, "Lig. yellowish green", 217, 228, 167 },
    { 121, "Med. yellowish orange", 231, 172, 88 },
    { 123, "Br. reddish orange", 211, 111, 76 },
    { 124, "Bright reddish violet", 146, 57, 120 },
    { 125, "Light orange", 234, 184, 146, 100 },
    { 126, "Tr. Bright bluish violet", 165, 165, 203 },
    { 127, "Gold", 220, 188, 129 },
    { 128, "Dark nougat", 174, 122, 89 },
    { 131, "Silver", 156, 163, 168 },
    { 133, "Neon orange", 213, 115, 61, 82 },
    { 134, "Neon green", 216, 221, 86 },
    { 135, "Sand blue", 116, 134, 157, 19 },
    { 136, "Sand violet", 135, 124, 144 },
    { 137, "Medium orange", 224, 152, 100 },
    { 138, "Sand yellow", 149, 138, 115 },
    { 140, "Earth blue", 32, 58, 86 },
    { 141, "Earth green", 39, 70, 45, 0 },
    { 143, "Tr. Flu. Blue", 207, 226, 247 },
    { 145, "Sand blue metallic", 121, 136, 161 },
    { 146, "Sand violet metallic", 149, 142, 163 },
    { 147, "Sand yellow metallic", 147, 135, 103 },
    { 148, "Dark grey metallic", 87, 88, 87 },
    { 149, "Black metallic", 22, 29, 50 },
    { 150, "Light grey metallic", 171, 173, 172 },
    { 151, "Sand green", 120, 144, 130, 34 },
    { 153, "Sand red", 149, 121, 119, 114 },
    { 154, "Dark red", 123, 46, 47 },
    { 157, "Tr. Flu. Yellow", 255, 246, 123 },
    { 158, "Tr. Flu. Red", 225, 164, 194 },
    { 168, "Gun metallic", 117, 108, 98 },
    { 176, "Red flip/flop", 151, 105, 91 },
    { 178, "Yellow flip/flop", 180, 132, 85 },
    { 179, "Silver flip/flop", 137, 135, 136 },
    { 180, "Curry", 215, 169, 75 },
    { 190, "Fire Yellow", 249, 214, 46 },
    { 191, "Flame yellowish orange", 232, 171, 45 },
    { 192, "Reddish brown", 105, 64, 40, 103 },
    { 193, "Flame reddish orange", 207, 96, 36 },
    { 194, "Medium stone grey", 163, 162, 165, 123 },
    { 195, "Royal blue", 70, 103, 164 },
    { 196, "Dark Royal blue", 35, 71, 139 },
    { 198, "Bright reddish lilac", 142, 66, 133 },
    { 199, "Dark stone grey", 99, 95, 98, 122 },
    { 200, "Lemon metalic", 130, 138, 93 },
    { 208, "Light stone grey", 229, 228, 223, 62 },
    { 209, "Dark Curry", 176, 142, 68 },
    { 210, "Faded green", 112, 149, 120 },
    { 211, "Turquoise", 121, 181, 181 },
    { 212, "Light Royal blue", 159, 195, 233 },
    { 213, "Medium Royal blue", 108, 129, 183 },
    { 216, "Rust", 144, 76, 42 },
    { 217, "Brown", 124, 92, 70, 111 },
    { 218, "Reddish lilac", 150, 112, 159 },
    { 219, "Lilac", 107, 98, 155 },
    { 220, "Light lilac", 167, 169, 206 },
    { 221, "Bright purple", 205, 98, 152 },
    { 222, "Light purple", 228, 173, 200 },
    { 223, "Light pink", 220, 144, 149 },
    { 224, "Light brick yellow", 240, 213, 160 },
    { 225, "Warm yellowish orange", 235, 184, 127 },
    { 226, "Cool yellow", 253, 234, 141, 73 },
    { 232, "Dove blue", 125, 187, 221 },
    { 268, "Medium lilac", 52, 43, 117 },
    { 301, "Slime green", 80, 109, 84, 1 },
    { 302, "Smoky grey", 91, 93, 105, 10 },
    { 303, "Dark blue", 0, 16, 176, 5 },
    { 304, "Parsley green", 44, 101, 29, 7 },
    { 305, "Steel blue", 82, 124, 174, 11 },
    { 306, "Storm blue", 51, 88, 130, 12 },
    { 307, "Lapis", 16, 42, 220, 13 },
    { 308, "Dark indigo", 61, 21, 133, 14 },
    { 309, "Sea green", 52, 142, 64, 16 },
    { 310, "Shamrock", 91, 154, 76, 17 },
    { 311, "Fossil", 159, 161, 172, 29 },
    { 312, "Mulberry", 89, 34, 89, 23 },
    { 313, "Forest green", 31, 128, 29, 24 },
    { 314, "Cadet blue", 159, 173, 192, 39 },
    { 315, "Electric blue", 9, 137, 207, 30 },
    { 316, "Eggplant", 123, 0, 123, 33 },
    { 317, "Moss", 124, 156, 107, 35 },
    { 318, "Artichoke", 138, 171, 133, 36 },
    { 319, "Sage green", 185, 196, 177, 37 },
    { 320, "Ghost grey", 202, 203, 209, 50 },
    { 321, "Lilac", 167, 94, 155, 42 },
    { 322, "Plum", 123, 47, 123, 43 },
    { 323, "Olivine", 148, 190, 129, 47 },
    { 324, "Laurel green", 168, 189, 153, 48 },
    { 325, "Quill grey", 223, 223, 222, 49 },
    { 327, "Crimson", 151, 0, 0, 56 },
    { 328, "Mint", 177, 229, 166, 60 },
    { 329, "Baby blue", 152, 194, 219, 64 },
    { 330, "Carnation pink", 255, 152, 220, 65 },
    { 331, "Persimmon", 255, 89, 89, 66 },
    { 332, "Maroon", 117, 0, 0, 69 },
    { 333, "Gold", 239, 184, 56, 70 },
    { 334, "Daisy orange", 248, 217, 109, 72 },
    { 335, "Pearl", 231, 231, 236, 75 },
    { 336, "Fog", 199, 212, 228, 76 },
    { 337, "Salmon", 255, 148, 148, 90 },
    { 338, "Terra Cotta", 190, 104, 98, 79 },
    { 339, "Cocoa", 86, 36, 36, 81 },
    { 340, "Wheat", 241, 231, 199, 84 },
    { 341, "Buttermilk", 254, 243, 187, 85 },
    { 342, "Mauve", 224, 178, 208, 77 },
    { 343, "Sunrise", 212, 144, 189, 78 },
    { 344, "Tawny", 150, 85, 85, 91 },
    { 345, "Rust", 143, 76, 42, 92 },
    { 346, "Cashmere", 211, 190, 150, 95 },
    { 347, "Khaki", 226, 220, 188, 96 },
    { 348, "Lily white", 237, 234, 234, 97 },
    { 349, "Seashell", 233, 218, 218, 98 },
    { 350, "Burgundy", 136, 62, 62, 102 },
    { 351, "Cork", 188, 155, 93, 104 },
    { 352, "Burlap", 199, 172, 120, 105 },
    { 353, "Beige", 202, 191, 163, 106 },
    { 354, "Oyster", 187, 179, 178, 107 },
    { 355, "Pine Cone", 108, 88, 75, 112 },
    { 356, "Fawn brown", 160, 132, 79, 113 },
    { 357, "Hurricane grey", 149, 137, 136, 115 },
    { 358, "Cloudy grey", 171, 168, 158, 116 },
    { 359, "Linen", 175, 148, 131, 117 },
    { 360, "Copper", 150, 103, 102, 118 },
    { 361, "Medium brown", 86, 66, 54, 120 },
    { 362, "Bronze", 126, 104, 63, 121 },
    { 363, "Flint", 105, 102, 92, 124 },
    { 364, "Dark taupe", 90, 76, 66, 125 },
    { 365, "Burnt Sienna", 106, 57, 9, 126 },
    { 1001, "Institutional white", 248, 248, 248, 86 },
    { 1002, "Mid gray", 205, 205, 205, 108 },
    { 1003, "Really black", 17, 17, 17, 127 },
    { 1004, "Really red", 255, 0, 0, 67 },
    { 1005, "Deep orange", 255, 176, 0, 57 },
    { 1006, "Alder", 180, 128, 255, 41 },
    { 1007, "Dusty Rose", 163, 75, 75, 80 },
    { 1008, "Olive", 193, 190, 66, 45 },
    { 1009, "New Yeller", 255, 255, 0, 58 },
    { 1010, "Really blue", 0, 0, 255, 22 },
    { 1011, "Navy blue", 0, 32, 96, 6 },
    { 1012, "Deep blue", 33, 84, 185, 4 },
    { 1013, "Cyan", 4, 175, 236, 40 },
    { 1014, "CGA brown", 170, 85, 0, 93 },
    { 1015, "Magenta", 170, 0, 170, 55 },
    { 1016, "Pink", 255, 102, 204, 53 },
    { 1017, "Deep orange", 255, 175, 0 },
    { 1018, "Teal", 18, 238, 212, 9 },
    { 1019, "Toothpaste", 0, 255, 255, 18 },
    { 1020, "Lime green", 0, 255, 0, 27 },
    { 1021, "Camo", 58, 125, 21, 15 },
    { 1022, "Grime", 127, 142, 100, 26 },
    { 1023, "Lavender", 140, 91, 159, 31 },
    { 1024, "Pastel light blue", 175, 221, 255, 38 },
    { 1025, "Pastel orange", 255, 201, 201, 89 },
    { 1026, "Pastel violet", 177, 167, 255, 52 },
    { 1027, "Pastel blue-green", 159, 243, 233, 28 },
    { 1028, "Pastel green", 204, 255, 204, 61 },
    { 1029, "Pastel yellow", 255, 255, 204, 74 },
    { 1030, "Pastel brown", 255, 204, 153, 99 },
    { 1031, "Royal purple", 98, 37, 209, 32 },
    { 1032, "Hot pink", 255, 0, 191, 54 },
}

local BrickColorMeta = { __type = "BrickColor" }
local BrickColorAliases = { name = "Name", number = "Number" }

function BrickColorMeta.__index(self, key)
    if key == "r" or key == "g" or key == "b" then
        return self.Color[key]
    end

    local alias = BrickColorAliases[key]
    if alias then
        return self[alias]
    end

    local member = rawget(BrickColorMeta, key)
    if member == nil then
        error(tostring(key) .. " is not a valid member of BrickColor", 2)
    end

    return member
end

sealFields(BrickColorMeta, {
    r = true, g = true, b = true, name = true, number = true,
})

function BrickColorMeta.__eq(a, b) return a.Number == b.Number end
function BrickColorMeta.__tostring(c) return c.Name end

local BrickColorsByNumber, BrickColorsByName, BrickColorPalette = {}, {}, {}

for _, row in ipairs(BrickColorRows) do
    local number, name, palette = row[1], row[2], row[6]
    BrickColorsByNumber[number] = row

    -- Gold, Rust, Lilac and Deep orange each name two colours, only one of them in the
    -- palette. The page does not say which a name means; the one Studio offers is the one a
    -- script's author would have seen.
    if palette or not BrickColorsByName[name] then
        BrickColorsByName[name] = row
    end
    if palette then
        BrickColorPalette[palette] = row
    end
end

local function newBrickColor(row)
    return sealed({
        Number = row[1],
        Name = row[2],
        Color = Color3.fromRGB(row[3], row[4], row[5]),
    }, BrickColorMeta)
end

-- "The smallest total distance (sum of absolute differences per channel)".
local function closestBrickColor(r, g, b)
    r, g, b = r * 255, g * 255, b * 255

    local best, bestDistance
    for _, row in ipairs(BrickColorRows) do
        local distance = math.abs(row[3] - r) + math.abs(row[4] - g) + math.abs(row[5] - b)
        if best == nil or distance < bestDistance then
            best, bestDistance = row, distance
        end
    end
    return best
end

local BrickColor = {}

function BrickColor.new(a, g, b)
    local row
    if g ~= nil or b ~= nil then
        row = closestBrickColor(numberArgument(a, 1, "new"), numberArgument(g, 2, "new"), numberArgument(b, 3, "new"))
    elseif type(a) == "number" then
        row = BrickColorsByNumber[a]
    elseif type(a) == "string" then
        row = BrickColorsByName[a]
    elseif type(a) == "table" and host.typeOf(a) == "Color3" then
        row = closestBrickColor(a.R, a.G, a.B)
    elseif a ~= nil then
        error(string.format("invalid argument #1 to 'new' (number, string or Color3 expected, got %s)",
            host.typeOf(a)), 2)
    end

    -- Medium stone grey is the documented answer for a name or number that is not a colour.
    return newBrickColor(row or BrickColorsByNumber[194])
end

function BrickColor.palette(index)
    local row = BrickColorPalette[index]
    if not row then
        error(string.format("BrickColor.palette: the index must be an integer from 0 to 127, got %s", tostring(index)), 2)
    end
    return newBrickColor(row)
end

-- A generator of its own, so that picking a colour does not disturb a sequence the script
-- seeded with math.randomseed.
local brickColorRandom = Random.new()

function BrickColor.random()
    return newBrickColor(BrickColorPalette[brickColorRandom:NextInteger(0, 127)])
end

for constructor, number in pairs({
    White = 1, Gray = 194, DarkGray = 199, Black = 26, Red = 21, Yellow = 24, Green = 28, Blue = 23,
}) do
    BrickColor[constructor] = function()
        return newBrickColor(BrickColorsByNumber[number])
    end
end

BrickColor.New = aliasOf(BrickColor.new)
BrickColor.Random = aliasOf(BrickColor.random)

-- ---------------------------------------------------------------------------
-- Objects with checked members
-- ---------------------------------------------------------------------------
--
-- Most types in this file are plain tables: components with no rules attached. The ones
-- below have rules - a write that must be rejected, an array that must be copied, contents
-- that must not be reachable with rawget - and a table cannot enforce any of them on a
-- field that is already present. These are userdata instead, which is also what `type`
-- says about them in Roblox.
--
-- STATE is how this file reaches an object's contents from outside its closures. It is a
-- private table, so no script can produce the key. A weak table keyed by the object would
-- be the obvious alternative and leaks: Luau has no ephemerons, so a SharedTable holding
-- itself would keep its own key alive.

local STATE = {}

local function newObject(kind, state)
    local object = newproxy(true)
    local meta = getmetatable(object)

    meta.__type = kind.Name
    meta.__eq = kind.Equals
    meta.__iter = kind.Iterate
    -- For the Viewport, which reads it raw: __index on a script's own userdata runs script code.
    meta.__uri = state.Uri

    function meta.__index(_, key)
        if key == STATE then
            return state
        end
        return kind.Read(state, key)
    end

    function meta.__newindex(_, key, value)
        kind.Write(state, key, value)
    end

    function meta.__tostring()
        return kind.Describe and kind.Describe(state) or kind.Name
    end

    meta.__metatable = "The metatable is locked"
    return object
end

local function stateOf(value, typeName)
    if type(value) == "userdata" and host.typeOf(value) == typeName then
        return value[STATE]
    end
    return nil
end

-- For a method or library function, where the caller's line is two frames up.
local function expectState(value, typeName, functionName)
    local state = stateOf(value, typeName)
    if state == nil then
        error(string.format("invalid argument #1 to '%s' (%s expected, got %s)",
            functionName, typeName, host.typeOf(value)), 3)
    end
    return state
end

-- An object whose members are a fixed set of named, checked properties.
--
-- Each field gives a Check that returns the value to store, or nil and what was expected.
-- Copy marks an array: it is copied both ways, so table.insert on what a read returned
-- does not reach the object. That is why AddToFilter exists.
local function propertyKind(name, fields, methods)
    local kind = { Name = name }

    -- Level 3 in both: this function, the metamethod in newObject, then the script.
    function kind.Read(state, key)
        local field = fields[key]
        if field then
            local value = state[key]
            if field.Copy and value ~= nil then
                value = table.clone(value)
                return field.ReadOnly and table.freeze(value) or value
            end
            return value
        end

        if methods and methods[key] then
            return methods[key]
        end

        error(string.format("%s is not a valid member of %s", tostring(key), name), 3)
    end

    function kind.Write(state, key, value)
        local field = fields[key]
        if not field then
            error(string.format("%s is not a valid member of %s", tostring(key), name), 3)
        end

        if value == nil and field.Optional then
            state[key] = nil
            return
        end

        local stored, expected = field.Check(value, state)
        if stored == nil then
            error(string.format("cannot set %s.%s: %s, got %s",
                name, key, expected, host.typeOf(value)), 3)
        end

        state[key] = stored
        if field.After then
            field.After(state)
        end
    end

    return kind
end

local function checkType(typeName)
    return function(value)
        if type(value) == typeName then return value end
        return nil, typeName .. " expected"
    end
end

local checkBoolean, checkString = checkType("boolean"), checkType("string")

local function checkNumber(value)
    if type(value) == "number" and value == value then return value end
    return nil, "number expected"
end

local function checkFiniteAtLeast(minimum)
    return function(value)
        if type(value) == "number" and value >= minimum and value < math.huge then return value end
        return nil, string.format("a finite number of at least %g expected", minimum)
    end
end

local function checkEnum(enumName)
    return function(value)
        if isEnumItem(value, enumName) then return value end
        return nil, "Enum." .. enumName .. " item expected"
    end
end

-- A bare table, told by its metatable rather than by typeof: typeof infers a value type
-- from the fields of a bare table, and {X = 1, Y = 2} is a table here.
local function isPlainTable(value)
    return type(value) == "table" and getmetatable(value) == nil
end

local function checkArray(accepts, expected)
    return function(value)
        if not isPlainTable(value) then
            return nil, expected
        end

        local copy = table.create(#value)
        for index = 1, #value do
            if not accepts(value[index]) then
                return nil, string.format("%s (element %d is a %s)",
                    expected, index, host.typeOf(value[index]))
            end
            copy[index] = value[index]
        end
        return copy
    end
end

local function isInstance(value) return host.typeOf(value) == "Instance" end

local checkInstances = checkArray(isInstance, "array of Instances expected")

-- ---------------------------------------------------------------------------
-- RaycastParams and OverlapParams
-- ---------------------------------------------------------------------------
--
-- Parameter holders. The queries that read them are in RobloxApi.Spatial.cs.

local function queryFields(extra)
    local fields = {
        ExcludeInstances = { Check = checkInstances, Copy = true, Optional = true },
        IncludeInstances = { Check = checkInstances, Copy = true, Optional = true },
        FilterDescendantsInstances = { Check = checkInstances, Copy = true },
        FilterType = { Check = checkEnum("RaycastFilterType") },
        CollisionGroup = { Check = checkString },
        RespectCanCollide = { Check = checkBoolean },
        BruteForceAllSlow = { Check = checkBoolean },
    }
    for name, field in pairs(extra) do
        fields[name] = field
    end
    return fields
end

local function queryMethods(typeName)
    return {
        AddToFilter = function(self, instances)
            local filter = expectState(self, typeName, "AddToFilter").FilterDescendantsInstances

            if isInstance(instances) then
                table.insert(filter, instances)
                return
            end

            local added, expected = checkInstances(instances)
            if added == nil then
                error("AddToFilter: an Instance or " .. expected, 2)
            end
            table.move(added, 1, #added, #filter + 1, filter)
        end,
    }
end

local function queryState()
    return {
        FilterDescendantsInstances = {},
        FilterType = Enum.RaycastFilterType.Exclude,
        CollisionGroup = "Default",
        RespectCanCollide = false,
        BruteForceAllSlow = false,
    }
end

local RaycastParamsKind = propertyKind("RaycastParams", queryFields({
    IgnoreWater = { Check = checkBoolean },
    Margin = { Check = checkFiniteAtLeast(0) },
    SizeGradient = { Check = checkFiniteAtLeast(-1) },
}), queryMethods("RaycastParams"))

local RaycastParams = {
    new = function()
        local state = queryState()
        state.IgnoreWater = false
        state.Margin = 0
        state.SizeGradient = 0
        return newObject(RaycastParamsKind, state)
    end,
}

local OverlapParamsKind = propertyKind("OverlapParams", queryFields({
    MaxParts = { Check = checkNumber },
    Tolerance = {
        Check = function(value)
            local number, expected = checkNumber(value)
            if number == nil then return nil, expected end
            return math.clamp(number, 0, 0.05)
        end,
    },
}), queryMethods("OverlapParams"))

local OverlapParams = {
    new = function()
        local state = queryState()
        state.MaxParts = 0
        state.Tolerance = 0
        return newObject(OverlapParamsKind, state)
    end,
}

-- ---------------------------------------------------------------------------
-- CatalogSearchParams
-- ---------------------------------------------------------------------------

local function enumArray(enumName)
    return {
        Check = checkArray(
            function(value) return isEnumItem(value, enumName) end,
            "array of Enum." .. enumName .. " items expected"),
        Copy = true,
        ReadOnly = true,
    }
end

local CatalogSearchParamsKind = propertyKind("CatalogSearchParams", {
    SearchKeyword = { Check = checkString },
    MinPrice = { Check = checkNumber },
    MaxPrice = { Check = checkNumber },
    SortType = { Check = checkEnum("CatalogSortType") },
    SortAggregation = { Check = checkEnum("CatalogSortAggregation") },
    CategoryFilter = { Check = checkEnum("CatalogCategoryFilter") },
    SalesTypeFilter = { Check = checkEnum("SalesTypeFilter") },
    BundleTypes = enumArray("BundleType"),
    AssetTypes = enumArray("AvatarAssetType"),
    IncludeOffSale = { Check = checkBoolean },
    CreatorName = { Check = checkString },
    CreatorType = { Check = checkEnum("CreatorTypeFilter") },
    CreatorId = { Check = checkNumber },
    -- Roblox documents the five sizes the search accepts but not whether the write or the
    -- search rejects another, so any number is stored.
    Limit = { Check = checkNumber },
})

local CatalogSearchParams = {
    new = function()
        return newObject(CatalogSearchParamsKind, {
            SearchKeyword = "",
            MinPrice = 0,
            MaxPrice = 2147483647,
            SortType = Enum.CatalogSortType.Relevance,
            SortAggregation = Enum.CatalogSortAggregation.AllTime,
            CategoryFilter = Enum.CatalogCategoryFilter.None,
            SalesTypeFilter = Enum.SalesTypeFilter.All,
            BundleTypes = {},
            AssetTypes = {},
            IncludeOffSale = false,
            CreatorName = "",
            CreatorType = Enum.CreatorTypeFilter.All,
            CreatorId = 0,
            Limit = 30,
        })
    end,
}

-- ---------------------------------------------------------------------------
-- FloatCurveKey, RotationCurveKey and ValueCurveKey
-- ---------------------------------------------------------------------------
--
-- One shape with three value types. The rule worth having is RightTangent's: only a cubic
-- segment has one, so writing it on any other key raises and leaving cubic clears it.

local function curveKeyType(typeName, defaultInterpolation, checkValue)
    local kind = propertyKind(typeName, {
        Time = { Check = checkNumber },
        Value = checkValue and { Check = checkValue }
            or { Check = function(value) return value end, Optional = true },
        Interpolation = {
            Check = checkEnum("KeyInterpolationMode"),
            After = function(state)
                if state.Interpolation.Name ~= "Cubic" then
                    state.RightTangent = nil
                end
            end,
        },
        LeftTangent = { Check = checkNumber, Optional = true },
        RightTangent = {
            Check = function(value, state)
                if state.Interpolation.Name ~= "Cubic" then
                    return nil, "only a key with Cubic interpolation has a right tangent"
                end
                return checkNumber(value)
            end,
            Optional = true,
        },
    })

    return {
        new = function(time, value, interpolation)
            local key = newObject(kind, {
                Interpolation = Enum.KeyInterpolationMode[defaultInterpolation],
            })
            local state = key[STATE]

            local function set(field, given, check)
                local stored, expected = check(given)
                if stored == nil then
                    error(string.format("%s.new: %s for %s, got %s",
                        typeName, expected, field, host.typeOf(given)), 3)
                end
                state[field] = stored
            end

            set("Time", time, checkNumber)

            if checkValue then
                set("Value", value, checkValue)
            else
                state.Value = value
            end

            if interpolation ~= nil then
                set("Interpolation", interpolation, checkEnum("KeyInterpolationMode"))
            end

            return key
        end,
    }
end

local FloatCurveKey = curveKeyType("FloatCurveKey", "Cubic", checkNumber)

local RotationCurveKey = curveKeyType("RotationCurveKey", "Cubic", function(value)
    if host.typeOf(value) == "CFrame" then return value end
    return nil, "CFrame expected"
end)

local ValueCurveKey = curveKeyType("ValueCurveKey", "Constant", nil)

-- ---------------------------------------------------------------------------
-- SharedTable
-- ---------------------------------------------------------------------------
--
-- Roblox's exists to share state between Actors running in parallel. There is one Luau
-- state here and nothing runs concurrently, so every operation is trivially atomic and
-- `update` calls its function exactly once.

local SharedTableKind = { Name = "SharedTable" }

-- "A serializable data type", which the documentation does not enumerate: the types that
-- are values, and not the parameter holders or anything referring to an Instance.
local SharableTypes = {}
for _, name in ipairs({
    "Axes", "BrickColor", "CFrame", "Color3", "ColorSequence", "ColorSequenceKeypoint",
    "DateTime", "EnumItem", "Faces", "Font", "NumberRange", "NumberSequence",
    "NumberSequenceKeypoint", "Path2DControlPoint", "PathWaypoint", "PhysicalProperties",
    "Ray", "Rect", "Region3", "Region3int16", "UDim", "UDim2", "Vector2", "Vector2int16",
    "Vector3", "Vector3int16",
}) do
    SharableTypes[name] = true
end

local SharableLuauTypes = { boolean = true, number = true, string = true, vector = true }

local function sharedKeyProblem(key)
    if type(key) == "string" then
        return nil
    end
    if type(key) == "number" and key >= 0 and key < 2 ^ 32 and key % 1 == 0 then
        return nil
    end
    return string.format(
        "a SharedTable key must be a string or a nonnegative integer less than 2^32, got %s",
        type(key) == "number" and tostring(key) or host.typeOf(key))
end

local function sharedValueProblem(value)
    if value == nil or SharableLuauTypes[type(value)] or stateOf(value, "SharedTable") then
        return nil
    end
    if isPlainTable(value) then
        return "a SharedTable cannot hold a Luau table; SharedTable.new converts one"
    end
    local typeName = host.typeOf(value)
    if SharableTypes[typeName] then
        return nil
    end
    return string.format("a SharedTable cannot hold a value of type %s", typeName)
end

local function newSharedTable(data, frozen)
    return newObject(SharedTableKind, { Data = data, Frozen = frozen })
end

function SharedTableKind.Read(state, key)
    local problem = sharedKeyProblem(key)
    if problem then error(problem, 3) end
    return state.Data[key]
end

local function writeShared(state, key, value, level)
    if state.Frozen then
        error("attempt to modify a frozen SharedTable", level + 1)
    end
    local problem = sharedKeyProblem(key) or sharedValueProblem(value)
    if problem then error(problem, level + 1) end
    state.Data[key] = value
end

function SharedTableKind.Write(state, key, value)
    writeShared(state, key, value, 3)
end

-- Over a copy, so a loop body that adds or removes elements cannot invalidate the walk.
function SharedTableKind.Iterate(self)
    return next, table.clone(self[STATE].Data)
end

-- Returns the converted table, or nil and the reason. `active` holds the tables being
-- converted, because a cyclic Luau table has no finite conversion.
local function toShared(source, active)
    if active[source] then
        return nil, "cannot build a SharedTable from a table that contains itself"
    end
    active[source] = true

    local data = {}
    for key, value in next, source do
        local problem = sharedKeyProblem(key)
        if problem then return nil, problem end

        if isPlainTable(value) then
            value, problem = toShared(value, active)
        else
            problem = sharedValueProblem(value)
        end
        if problem then return nil, problem end

        data[key] = value
    end

    active[source] = nil
    return newSharedTable(data, false)
end

-- `copies` maps an original's state to its clone, so a graph that refers to one table
-- twice, or to itself, keeps that shape.
local function cloneShared(state, deep, frozen, copies)
    local data = table.clone(state.Data)
    local copy = newSharedTable(data, frozen)
    copies[state] = copy

    if deep then
        for key, value in next, state.Data do
            local inner = stateOf(value, "SharedTable")
            if inner then
                data[key] = copies[inner] or cloneShared(inner, true, frozen, copies)
            end
        end
    end

    return copy
end

local SharedTable = {
    new = function(source)
        if source == nil then
            return newSharedTable({}, false)
        end
        if not isPlainTable(source) then
            error("SharedTable.new expects a table, got " .. host.typeOf(source), 2)
        end

        local shared, problem = toShared(source, {})
        if shared == nil then error(problem, 2) end
        return shared
    end,

    clear = function(st)
        local state = expectState(st, "SharedTable", "clear")
        if state.Frozen then error("attempt to modify a frozen SharedTable", 2) end
        table.clear(state.Data)
    end,

    clone = function(st, deep)
        return cloneShared(expectState(st, "SharedTable", "clone"), deep == true, false, {})
    end,

    cloneAndFreeze = function(st, deep)
        return cloneShared(expectState(st, "SharedTable", "cloneAndFreeze"), deep == true, true, {})
    end,

    increment = function(st, key, delta)
        local state = expectState(st, "SharedTable", "increment")
        if type(delta) ~= "number" then
            error("SharedTable.increment: delta must be a number, got " .. host.typeOf(delta), 2)
        end

        local original = state.Data[key]
        if type(original) ~= "number" then
            error(string.format("SharedTable.increment: the element '%s' must be a number, got %s",
                tostring(key), host.typeOf(original)), 2)
        end

        writeShared(state, key, original + delta, 2)
        return original
    end,

    isFrozen = function(st)
        return expectState(st, "SharedTable", "isFrozen").Frozen
    end,

    size = function(st)
        local count = 0
        for _ in next, expectState(st, "SharedTable", "size").Data do
            count += 1
        end
        return count
    end,

    update = function(st, key, f)
        local state = expectState(st, "SharedTable", "update")
        if state.Frozen then error("attempt to modify a frozen SharedTable", 2) end

        local problem = sharedKeyProblem(key)
        if problem then error(problem, 2) end
        writeShared(state, key, f(state.Data[key]), 2)
    end,
}

-- ---------------------------------------------------------------------------
-- InstanceHandle
-- ---------------------------------------------------------------------------
--
-- Roblox's handle is weak and its target may not have replicated yet. Nothing streams or
-- replicates here and the bridge keeps every instance for the life of the VM, so a target
-- is always available: Get always answers and Wait never has anything to wait for.

local InstanceHandleMethods = {}

function InstanceHandleMethods.Get(self)
    return expectState(self, "InstanceHandle", "Get").Target
end

function InstanceHandleMethods.Wait(self, timeout)
    local state = expectState(self, "InstanceHandle", "Wait")
    if timeout ~= nil and not (type(timeout) == "number" and timeout > 0) then
        error("InstanceHandle:Wait expects a timeout greater than zero", 2)
    end
    return state.Target
end

local InstanceHandleKind = propertyKind("InstanceHandle", {}, InstanceHandleMethods)

function InstanceHandleKind.Equals(a, b)
    return a[STATE].Target == b[STATE].Target
end

local InstanceHandle = {
    new = function(instance)
        if instance ~= nil and not isInstance(instance) then
            error("InstanceHandle.new expects an Instance or nil, got " .. host.typeOf(instance), 2)
        end
        return newObject(InstanceHandleKind, { Target = instance })
    end,
}

-- ---------------------------------------------------------------------------
-- SecurityCapabilities
-- ---------------------------------------------------------------------------
--
-- The set, which is all the type is. Nothing here enforces a capability.

local SecurityCapabilitiesKind

-- Both forms every member documents: a tuple of items, or one other set.
local function capabilityItems(functionName, ...)
    local other = stateOf((...), "SecurityCapabilities")
    if other then
        return other
    end

    local items = {}
    for index = 1, select("#", ...) do
        local item = select(index, ...)
        if not isEnumItem(item, "SecurityCapability") then
            error(string.format(
                "SecurityCapabilities %s expects Enum.SecurityCapability items, got %s",
                functionName, host.typeOf(item)), 3)
        end
        items[item.Name] = item
    end
    return items
end

SecurityCapabilitiesKind = propertyKind("SecurityCapabilities", {}, {
    Add = function(self, ...)
        local set = table.clone(expectState(self, "SecurityCapabilities", "Add"))
        for name, item in next, capabilityItems("Add", ...) do
            set[name] = item
        end
        return newObject(SecurityCapabilitiesKind, set)
    end,

    Remove = function(self, ...)
        local set = table.clone(expectState(self, "SecurityCapabilities", "Remove"))
        for name in next, capabilityItems("Remove", ...) do
            set[name] = nil
        end
        return newObject(SecurityCapabilitiesKind, set)
    end,

    Contains = function(self, ...)
        local set = expectState(self, "SecurityCapabilities", "Contains")
        for name in next, capabilityItems("Contains", ...) do
            if not set[name] then return false end
        end
        return true
    end,
})

function SecurityCapabilitiesKind.Equals(a, b)
    a, b = a[STATE], b[STATE]
    for name in next, a do
        if not b[name] then return false end
    end
    for name in next, b do
        if not a[name] then return false end
    end
    return true
end

function SecurityCapabilitiesKind.Describe(set)
    local names = {}
    for name in next, set do
        table.insert(names, name)
    end
    table.sort(names)
    return table.concat(names, " | ")
end

local SecurityCapabilities = {
    new = function(...)
        return newObject(SecurityCapabilitiesKind, table.clone(capabilityItems("new", ...)))
    end,

    fromCurrent = function()
        error(
            "SecurityCapabilities.fromCurrent is not implemented: it reports the capabilities " ..
            "Roblox granted the calling function, and this emulator has no capability sandbox " ..
            "to have granted any. SecurityCapabilities.new works.",
            2)
    end,
}

-- ---------------------------------------------------------------------------
-- Content
-- ---------------------------------------------------------------------------

local ContentKind = { Name = "Content" }

function ContentKind.Read(state, key)
    if key == "SourceType" then
        return Enum.ContentSourceType[state.Source]
    elseif key == "Uri" or key == "Object" then
        return state[key]
    end
    error(string.format("%s is not a valid member of Content", tostring(key)), 3)
end

function ContentKind.Write(_, key)
    error(string.format("Content.%s cannot be assigned to", tostring(key)), 3)
end

function ContentKind.Equals(a, b)
    a, b = a[STATE], b[STATE]
    return a.Source == b.Source and a.Uri == b.Uri and a.Object == b.Object
end

function ContentKind.Describe(state)
    return string.format("Content(%s)",
        state.Uri or (state.Object and tostring(state.Object)) or "None")
end

local Content = { none = newObject(ContentKind, { Source = "None" }) }

function Content.fromUri(uri)
    if type(uri) ~= "string" then
        error("Content.fromUri expects a string, got " .. host.typeOf(uri), 2)
    end
    if uri == "" then
        return Content.none
    end
    return newObject(ContentKind, { Source = "Uri", Uri = uri })
end

function Content.fromAssetId(assetId)
    if type(assetId) ~= "number" or assetId ~= assetId or math.abs(assetId) == math.huge then
        error("Content.fromAssetId expects a finite number", 2)
    end
    if assetId == 0 then
        return Content.none
    end
    return Content.fromUri("rbxassetid://" .. tostring(assetId))
end

function Content.fromObject(object)
    if not isInstance(object) then
        error("Content.fromObject expects an Object, got " .. host.typeOf(object), 2)
    end
    return newObject(ContentKind, { Source = "Object", Object = object })
end

-- ---------------------------------------------------------------------------
-- User
-- ---------------------------------------------------------------------------

local User = {
    fromId = function()
        error(
            "User.fromId is not implemented: Roblox accepts only an id above its global user " ..
            "id range and does not publish where that range ends, so this emulator cannot tell " ..
            "a valid domain user id from an ordinary UserId.",
            2)
    end,
    fromString = function()
        error(
            "User.fromString is not implemented: the string is Roblox's own encoding of a " ..
            "domain and a user id, and its format is not published.",
            2)
    end,
}

-- ---------------------------------------------------------------------------
-- PathWaypoint and DockWidgetPluginGuiInfo
-- ---------------------------------------------------------------------------

local PathWaypointMeta = { __type = "PathWaypoint" }
PathWaypointMeta.__index = PathWaypointMeta

function PathWaypointMeta.__eq(a, b)
    return a.Position == b.Position and a.Action == b.Action and a.Label == b.Label
end

function PathWaypointMeta.__tostring(w)
    return string.format("{%s}, %s, %s", tostring(w.Position), tostring(w.Action), w.Label)
end

local PathWaypoint = {
    new = function(position, action, label)
        return setmetatable({
            Position = position or newVector3(0, 0, 0),
            Action = action or Enum.PathWaypointAction.Walk,
            Label = label or "",
        }, PathWaypointMeta)
    end,
}

local DockWidgetPluginGuiInfoMeta = { __type = "DockWidgetPluginGuiInfo" }
DockWidgetPluginGuiInfoMeta.__index = DockWidgetPluginGuiInfoMeta

local DockWidgetPluginGuiInfo = {
    new = function(initialDockState, initialEnabled, overrideRestore, floatX, floatY, minWidth, minHeight)
        return setmetatable({
            InitialDockState = initialDockState or Enum.InitialDockState.Right,
            InitialEnabled = initialEnabled or false,
            InitialEnabledShouldOverrideRestore = overrideRestore or false,
            FloatingXSize = floatX or 0,
            FloatingYSize = floatY or 0,
            MinWidth = minWidth or 0,
            MinHeight = minHeight or 0,
        }, DockWidgetPluginGuiInfoMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- Vector2int16 and Region3int16
-- ---------------------------------------------------------------------------

local Vector2int16Meta = { __type = "Vector2int16" }

local function newVector2int16(x, y)
    return setmetatable({ X = toInt16(x or 0), Y = toInt16(y or 0) }, Vector2int16Meta)
end

function Vector2int16Meta.__index(self, key)
    -- The lowercase members are deprecated in Roblox and still present.
    if key == "x" then
        return self.X
    elseif key == "y" then
        return self.Y
    end
    return rawget(Vector2int16Meta, key)
end

function Vector2int16Meta.__add(a, b) return newVector2int16(a.X + b.X, a.Y + b.Y) end
function Vector2int16Meta.__sub(a, b) return newVector2int16(a.X - b.X, a.Y - b.Y) end
function Vector2int16Meta.__unm(a) return newVector2int16(-a.X, -a.Y) end
function Vector2int16Meta.__eq(a, b) return a.X == b.X and a.Y == b.Y end
function Vector2int16Meta.__tostring(v) return string.format("%d, %d", v.X, v.Y) end

function Vector2int16Meta.__mul(a, b)
    if type(a) == "number" then
        a, b = b, a
    end
    if type(b) == "number" then
        return newVector2int16(a.X * b, a.Y * b)
    end
    return newVector2int16(a.X * b.X, a.Y * b.Y)
end

-- Rounded as Vector3int16's are.
function Vector2int16Meta.__div(a, b)
    if type(b) == "number" then
        return newVector2int16((math.modf(a.X / b)), (math.modf(a.Y / b)))
    end
    return newVector2int16(a.X / b.X, a.Y / b.Y)
end

local Vector2int16 = { new = newVector2int16 }

local Region3int16Meta = { __type = "Region3int16" }
Region3int16Meta.__index = Region3int16Meta

function Region3int16Meta.__eq(a, b) return a.Min == b.Min and a.Max == b.Max end
function Region3int16Meta.__tostring(r) return tostring(r.Min) .. "; " .. tostring(r.Max) end

local Region3int16 = {
    new = function(min, max)
        return setmetatable({
            Min = min or newVector3int16(0, 0, 0),
            Max = max or newVector3int16(0, 0, 0),
        }, Region3int16Meta)
    end,
}

-- ---------------------------------------------------------------------------
-- DateTime
-- ---------------------------------------------------------------------------
--
-- The calendar is arithmetic on the millisecond count, done here because os.date does not
-- cover Roblox's range of years 1400 to 9999. The time zone is the one thing that cannot
-- be computed, and comes from the host.

local MILLIS_PER_DAY = 86400000
local MIN_MILLIS, MAX_MILLIS = -17987443200000, 253402300799999

-- Days since 1970-01-01 in the proleptic Gregorian calendar. Years are counted from
-- March, which puts the leap day last and makes every month length a linear formula.
local function daysFromCivil(year, month, day)
    if month <= 2 then year -= 1 end
    local era = year // 400
    local yearOfEra = year - era * 400
    local dayOfYear = (153 * ((month + 9) % 12) + 2) // 5 + day - 1
    return era * 146097 + yearOfEra * 365 + yearOfEra // 4 - yearOfEra // 100 + dayOfYear - 719468
end

local function civilFromDays(days)
    days += 719468
    local era = days // 146097
    local dayOfEra = days - era * 146097
    local yearOfEra = (dayOfEra - dayOfEra // 1460 + dayOfEra // 36524 - dayOfEra // 146096) // 365
    local dayOfYear = dayOfEra - (365 * yearOfEra + yearOfEra // 4 - yearOfEra // 100)
    local shifted = (5 * dayOfYear + 2) // 153
    local month = (shifted + 2) % 12 + 1
    return yearOfEra + era * 400 + (month <= 2 and 1 or 0), month, dayOfYear - (153 * shifted + 2) // 5 + 1
end

local function timeParts(millis)
    local year, month, day = civilFromDays(millis // MILLIS_PER_DAY)
    local rest = millis % MILLIS_PER_DAY
    return {
        Year = year,
        Month = month,
        Day = day,
        Hour = rest // 3600000,
        Minute = rest // 60000 % 60,
        Second = rest // 1000 % 60,
        Millisecond = rest % 1000,
    }
end

-- Milliseconds for a set of units, or nil and the reason. A date that does not exist is an
-- error; a time unit out of its range rolls over, which the arithmetic does by itself.
local function millisFromUnits(year, month, day, hour, minute, second, millisecond)
    local units = {
        year or 1970, month or 1, day or 1, hour or 0, minute or 0, second or 0, millisecond or 0,
    }
    for index, value in ipairs(units) do
        if type(value) ~= "number" or value ~= value or math.abs(value) == math.huge then
            return nil, "expects finite numbers, got " .. host.typeOf(value)
        end
        units[index] = math.floor(value)
    end

    year, month, day = units[1], units[2], units[3]
    local valid = year >= 1400 and year <= 9999 and month >= 1 and month <= 12 and day >= 1

    if valid then
        local nextYear, nextMonth = year, month + 1
        if nextMonth == 13 then nextYear, nextMonth = year + 1, 1 end
        valid = day <= daysFromCivil(nextYear, nextMonth, 1) - daysFromCivil(year, month, 1)
    end
    if not valid then
        return nil, string.format("was given an invalid date: %d-%d-%d", year, month, day)
    end

    local millis = daysFromCivil(year, month, day) * MILLIS_PER_DAY
        + units[4] * 3600000 + units[5] * 60000 + units[6] * 1000 + units[7]
    if millis < MIN_MILLIS or millis > MAX_MILLIS then
        return nil, "is outside the years 1400 to 9999"
    end
    return millis
end

local EnglishNames = {
    Months = {
        "January", "February", "March", "April", "May", "June", "July", "August",
        "September", "October", "November", "December",
    },
    Days = { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" },
    Month = function(self, index, short)
        return short and string.sub(self.Months[index], 1, 3) or self.Months[index]
    end,
    Day = function(self, index, length)
        return length and string.sub(self.Days[index], 1, length) or self.Days[index]
    end,
    Meridiem = function(_, hour, _, lower)
        local text = hour < 12 and "AM" or "PM"
        return lower and string.lower(text) or text
    end,
}

local ChineseNames = {
    Months = { "一", "二", "三", "四", "五", "六", "七", "八", "九", "十", "十一", "十二" },
    Days = { "日", "一", "二", "三", "四", "五", "六" },
    Month = function(self, index, short)
        return (short and tostring(index) or self.Months[index]) .. "月"
    end,
    Day = function(self, index, length)
        return (length == 2 and "" or length == 3 and "周" or "星期") .. self.Days[index]
    end,
    -- The six periods Roblox lists. It does not give their hours; these are the ones the
    -- token set's origin, moment.js, uses for the same six words.
    Meridiem = function(_, hour, minute)
        local clock = hour * 100 + minute
        return clock < 600 and "凌晨" or clock < 900 and "早上" or clock < 1130 and "上午"
            or clock < 1230 and "中午" or clock < 1800 and "下午" or "晚上"
    end,
}

-- The composite formats of the two locales Roblox's page spells out.
local EnglishFormats = {
    LT = "h:mm A", LTS = "h:mm:ss A",
    L = "MM/DD/YYYY", l = "M/D/YYYY",
    LL = "MMMM D, YYYY", ll = "MMM D, YYYY",
    LLL = "MMMM D, YYYY h:mm A", lll = "MMM D, YYYY h:mm A",
    LLLL = "dddd, MMMM D, YYYY h:mm A", llll = "ddd, MMM D, YYYY h:mm A",
}

local ChineseFormats = {
    LT = "HH:mm", LTS = "HH:mm:ss",
    L = "YYYY/MM/DD", l = "YYYY/M/D",
    LL = "YYYY年M月D日", ll = "YYYY年M月D日",
    LLL = "YYYY年M月D日Ah点mm分", lll = "YYYY年M月D日 HH:mm",
    LLLL = "YYYY年M月D日ddddAh点mm分", llll = "YYYY年M月D日dddd HH:mm",
}

local function padded(width, read)
    return function(parts) return string.format("%0" .. width .. "d", read(parts)) end
end

local function hour12(parts) return (parts.Hour + 11) % 12 + 1 end

local function dayOfYear(parts)
    return daysFromCivil(parts.Year, parts.Month, parts.Day) - daysFromCivil(parts.Year, 1, 1) + 1
end

-- 1 for Sunday. 1970-01-01 was a Thursday.
local function weekday(parts)
    return (daysFromCivil(parts.Year, parts.Month, parts.Day) + 4) % 7 + 1
end

local NumericTokens = {
    YYYY = padded(4, function(p) return p.Year end),
    YY = padded(2, function(p) return p.Year % 100 end),
    MM = padded(2, function(p) return p.Month end),
    M = padded(1, function(p) return p.Month end),
    DDDD = padded(3, dayOfYear),
    DDD = padded(1, dayOfYear),
    DD = padded(2, function(p) return p.Day end),
    D = padded(1, function(p) return p.Day end),
    d = padded(1, function(p) return weekday(p) - 1 end),
    HH = padded(2, function(p) return p.Hour end),
    H = padded(1, function(p) return p.Hour end),
    hh = padded(2, hour12),
    h = padded(1, hour12),
    mm = padded(2, function(p) return p.Minute end),
    m = padded(1, function(p) return p.Minute end),
    ss = padded(2, function(p) return p.Second end),
    s = padded(1, function(p) return p.Second end),
    SSS = padded(3, function(p) return p.Millisecond end),
    SS = padded(2, function(p) return p.Millisecond // 10 end),
    S = padded(1, function(p) return p.Millisecond // 100 end),
}

local NamedTokens = {
    MMMM = function(names, p) return names:Month(p.Month, false) end,
    MMM = function(names, p) return names:Month(p.Month, true) end,
    dddd = function(names, p) return names:Day(weekday(p), nil) end,
    ddd = function(names, p) return names:Day(weekday(p), 3) end,
    dd = function(names, p) return names:Day(weekday(p), 2) end,
    A = function(names, p) return names:Meridiem(p.Hour, p.Minute, false) end,
    a = function(names, p) return names:Meridiem(p.Hour, p.Minute, true) end,
}

-- Returns the text, or nil and the reason.
local function formatTime(parts, format, locale)
    local tag = string.gsub(string.lower(locale), "_", "-")
    local names, formats

    if tag == "zh-cn" then
        names, formats = ChineseNames, ChineseFormats
    elseif tag == "en" or tag == "en-us" then
        names, formats = EnglishNames, EnglishFormats
    elseif string.sub(tag, 1, 3) == "en-" then
        names = EnglishNames
    end

    local pieces = {}
    local position = 1

    while position <= #format do
        local length = 4
        local text

        -- Longest first, so MMMM is not read as MM twice.
        while length > 0 do
            local token = string.sub(format, position, position + length - 1)

            if #token == length then
                if NumericTokens[token] then
                    text = NumericTokens[token](parts)
                elseif NamedTokens[token] or EnglishFormats[token] then
                    if NamedTokens[token] and names then
                        text = NamedTokens[token](names, parts)
                    elseif EnglishFormats[token] and formats then
                        text = formatTime(parts, formats[token], locale)
                    else
                        return nil, string.format(
                            "the token '%s' is not implemented for the locale '%s': its form there " ..
                            "is Roblox's own locale data, which it documents for en-us and zh-cn only",
                            token, locale)
                    end
                end
            end

            if text then break end
            length -= 1
        end

        if text == nil then
            length = 1
            text = string.sub(format, position, position)
        end

        table.insert(pieces, text)
        position += length
    end

    return table.concat(pieces)
end

local DateTimeMeta = { __type = "DateTime" }
local DateTimeMethods = {}

local function newDateTime(millis)
    return sealed({ UnixTimestampMillis = millis }, DateTimeMeta)
end

function DateTimeMeta.__index(self, key)
    if key == "UnixTimestamp" then
        return rawget(self, "UnixTimestampMillis") // 1000
    end
    return DateTimeMethods[key]
        or error(string.format("%s is not a valid member of DateTime", tostring(key)), 2)
end

function DateTimeMeta.__eq(a, b) return a.UnixTimestampMillis == b.UnixTimestampMillis end
function DateTimeMeta.__tostring(d) return string.format("%d", d.UnixTimestampMillis) end

local function localMillis(dateTime)
    local millis = dateTime.UnixTimestampMillis
    return millis + host.localOffsetMillis(millis)
end

function DateTimeMethods:ToUniversalTime()
    return timeParts(self.UnixTimestampMillis)
end

function DateTimeMethods:ToLocalTime()
    return timeParts(localMillis(self))
end

-- Roblox's example has no fraction and its text says the result round-trips through
-- fromIsoDate. Both hold only if the fraction appears when there is one.
function DateTimeMethods:ToIsoDate()
    local p = timeParts(self.UnixTimestampMillis)
    return string.format("%04d-%02d-%02dT%02d:%02d:%02d%sZ",
        p.Year, p.Month, p.Day, p.Hour, p.Minute, p.Second,
        p.Millisecond > 0 and string.format(".%03d", p.Millisecond) or "")
end

local function formatMethod(name, millisOf)
    return function(self, format, locale)
        if type(format) ~= "string" or type(locale) ~= "string" then
            error(string.format("DateTime:%s expects a format string and a locale string", name), 2)
        end
        local text, problem = formatTime(timeParts(millisOf(self)), format, locale)
        if text == nil then
            error(string.format("DateTime:%s: %s", name, problem), 2)
        end
        return text
    end
end

DateTimeMethods.FormatUniversalTime =
    formatMethod("FormatUniversalTime", function(d) return d.UnixTimestampMillis end)
DateTimeMethods.FormatLocalTime = formatMethod("FormatLocalTime", localMillis)

local function fromTimestamp(name, scale)
    return function(timestamp)
        timestamp = if timestamp == nil then 0 else timestamp
        if type(timestamp) ~= "number" then
            error(string.format("DateTime.%s expects a number, got %s", name, host.typeOf(timestamp)), 2)
        end
        local millis = math.floor(timestamp) * scale
        if not (millis >= MIN_MILLIS and millis <= MAX_MILLIS) then
            error(string.format("DateTime.%s: the timestamp is outside the years 1400 to 9999", name), 2)
        end
        return newDateTime(millis)
    end
end

local DateTime = {
    now = function() return newDateTime(host.unixMillis()) end,
    fromUnixTimestamp = fromTimestamp("fromUnixTimestamp", 1000),
    fromUnixTimestampMillis = fromTimestamp("fromUnixTimestampMillis", 1),

    fromUniversalTime = function(...)
        local millis, problem = millisFromUnits(...)
        if millis == nil then error("DateTime.fromUniversalTime " .. problem, 2) end
        return newDateTime(millis)
    end,

    fromLocalTime = function(...)
        local millis, problem = millisFromUnits(...)
        if millis == nil then error("DateTime.fromLocalTime " .. problem, 2) end
        return newDateTime(host.localToUniversalMillis(millis))
    end,

    -- nil for anything that does not parse, which is Roblox's documented answer and not a
    -- refusal. A missing time is midnight and a missing zone is UTC.
    fromIsoDate = function(isoDate)
        if type(isoDate) ~= "string" then
            error("DateTime.fromIsoDate expects a string, got " .. host.typeOf(isoDate), 2)
        end

        local year, month, day, rest = string.match(isoDate, "^(%d%d%d%d)%-(%d%d)%-(%d%d)(.*)$")
        if year == nil then return nil end

        local hour, minute, second, fraction = "0", "0", "0", ""
        local offset = 0

        if rest ~= "" then
            hour, minute, rest = string.match(rest, "^[Tt ](%d%d):(%d%d)(.*)$")
            if hour == nil then return nil end

            local digits, tail = string.match(rest, "^:(%d%d)(.*)$")
            if digits then
                second, rest = digits, tail
                digits, tail = string.match(rest, "^[%.,](%d+)(.*)$")
                if digits then
                    fraction, rest = digits, tail
                end
            end

            if rest ~= "" and rest ~= "Z" and rest ~= "z" then
                local sign, hours, minutes = string.match(rest, "^([%+%-])(%d%d):?(%d%d)$")
                if sign == nil then return nil end
                offset = (tonumber(hours) * 60 + tonumber(minutes)) * (sign == "-" and -1 or 1)
            end
        end

        if tonumber(hour) > 23 or tonumber(minute) > 59 or tonumber(second) > 59 then
            return nil
        end

        local millis = millisFromUnits(
            tonumber(year), tonumber(month), tonumber(day),
            tonumber(hour), tonumber(minute) - offset, tonumber(second),
            tonumber(string.sub(fraction .. "000", 1, 3)))
        return millis and newDateTime(millis)
    end,
}

-- ---------------------------------------------------------------------------
-- Install
-- ---------------------------------------------------------------------------

-- An operator a type does not define must fail as it does on a userdata, naming the type.
-- Luau names a table operand "table" (luaT_objtypenamestr honours __type on userdata alone),
-- so without these `Vector2 // Vector2` said "on table" where a real client says "on Vector2",
-- and Luraph v15.2 compares that text and spins in a detection loop when it differs. The
-- formats are ldebug.cpp's own. Each is installed only where the type has no metamethod of its
-- own, and level 2 blames the line with the operator, as the VM's own error does. The names
-- come from host.typeOf, which is what Luau's luaT_objtypename answers for every operand a
-- script can hand in: the vector metatable carries __type, and a plain table is "table".
local refuseMissingOperators
do
    local typeOf = host.typeOf

    local function arithmetic(op)
        return function(a, b)
            local left, right = typeOf(a), typeOf(b)
            if left == right then
                error(string.format("attempt to perform arithmetic (%s) on %s", op, left), 2)
            end
            error(string.format("attempt to perform arithmetic (%s) on %s and %s", op, left, right), 2)
        end
    end

    local function compare(op)
        return function(a, b)
            error(string.format("attempt to compare %s %s %s", typeOf(a), op, typeOf(b)), 2)
        end
    end

    local refusals = {
        __add = arithmetic("add"), __sub = arithmetic("sub"), __mul = arithmetic("mul"),
        __div = arithmetic("div"), __idiv = arithmetic("idiv"), __mod = arithmetic("mod"),
        __pow = arithmetic("pow"), __unm = arithmetic("unm"),
        __lt = compare("<"), __le = compare("<="),
        __concat = function(a, b)
            error(string.format("attempt to concatenate %s with %s", typeOf(a), typeOf(b)), 2)
        end,
        __len = function(a)
            error(string.format("attempt to get length of a %s value", typeOf(a)), 2)
        end,
        __call = function(a)
            error(string.format("attempt to call a %s value", typeOf(a)), 2)
        end,
    }

    function refuseMissingOperators(meta)
        for event, refusal in refusals do
            if rawget(meta, event) == nil then
                rawset(meta, event, refusal)
            end
        end
    end
end

-- Every function a script can reach becomes a C closure, as a client's engine functions
-- are, so that debug.info answers "[C]", -1, its own name, 0 and true (Lua.PushEngineFunction).
-- The Luau body is still what runs; only the closure a script holds changes, so the file's
-- own locals keep calling the body directly. One wrapper per function object, so two
-- slots that held the same function still do (CFrame's lowercase methods; an alias made
-- with aliasOf is already its own object and gets its own wrapper). The shared wrapper is
-- named after the capitalised key. A frozen table cannot take the wrappers and is left.
local function wrapEngineFunctions(t)
    if table.isfrozen(t) then
        return
    end

    local names = {}
    for key, value in t do
        if type(value) == "function" and type(key) == "string" then
            local current = names[value]
            if current == nil or (string.find(key, "^%u") and not string.find(current, "^%u")) then
                names[value] = key
            end
        end
    end

    local slots = {}
    for key, value in t do
        if type(value) == "function" and type(key) == "string" then
            slots[key] = value
        end
    end

    local made = {}
    for key, value in slots do
        made[value] = made[value] or host.engineFunction(value, names[value])
        rawset(t, key, made[value])
    end
end

-- Tables here and userdata in Roblox, so `type` says userdata and the metatable is locked.
for _, meta in {
    Vector2Meta, CFrameMeta, Color3Meta, UDimMeta, UDim2Meta, Path2DControlPointMeta, RayMeta,
    NumberRangeMeta, NumberSequenceKeypointMeta, NumberSequenceMeta, ColorSequenceKeypointMeta,
    ColorSequenceMeta, Region3Meta, RectMeta, Vector3int16Meta, AxesMeta, FacesMeta, FontMeta,
    PhysicalPropertiesMeta, TweenInfoMeta, RandomMeta, BrickColorMeta, PathWaypointMeta,
    DockWidgetPluginGuiInfoMeta, Vector2int16Meta, Region3int16Meta, DateTimeMeta,
} do
    host.markOpaque(meta)
    refuseMissingOperators(meta)
    wrapEngineFunctions(meta)
    meta.__metatable = "The metatable is locked"
end

-- What the managed side needs of the types above, taken now so that a script replacing a
-- global does not change what the engine's own methods answer.
do
    local newKeys = {
        FloatCurveKey = FloatCurveKey.new,
        RotationCurveKey = RotationCurveKey.new,
    }

    local RaycastResultKind = {
        Name = "RaycastResult",
        Read = function(state, key)
            local value = state[key]
            if value == nil then
                error(string.format("%s is not a valid member of RaycastResult", tostring(key)), 3)
            end
            return value
        end,
        Write = function(state, key)
            error(string.format(state[key] == nil and "%s is not a valid member of RaycastResult"
                or "RaycastResult.%s is read-only", tostring(key)), 3)
        end,
        Describe = function(state)
            return string.format("RaycastResult{%s @ %s; normal = %s; material = %s}",
                tostring(state.Instance), tostring(state.Position), tostring(state.Normal), tostring(state.Material))
        end,
    }

    Prelude.managed = {
        -- The key's five fields, or nothing for a value that is not that type of key.
        readKey = function(value, typeName)
            local state = stateOf(value, typeName)
            if state then
                return state.Time, state.Value, state.Interpolation.Name, state.LeftTangent, state.RightTangent
            end
            return nil
        end,

        newKey = function(typeName, time, value, interpolation, left, right)
            local key = newKeys[typeName](time, value, interpolation)
            key.LeftTangent = left
            if right ~= nil then
                key.RightTangent = right
            end
            return key
        end,

        lerpCFrame = CFrameMeta.Lerp,

        readPoint = function(value)
            if host.typeOf(value) ~= "Path2DControlPoint" then
                return nil
            end
            local p, l, r = value.Position, value.LeftTangent, value.RightTangent
            return p.X.Scale, p.X.Offset, p.Y.Scale, p.Y.Offset,
                l.X.Scale, l.X.Offset, l.Y.Scale, l.Y.Offset,
                r.X.Scale, r.X.Offset, r.Y.Scale, r.Y.Offset
        end,

        newPoint = function(px, pX, py, pY, lx, lX, ly, lY, rx, rX, ry, rY)
            return newPath2DControlPoint(
                newUDim2(px, pX, py, pY), newUDim2(lx, lX, ly, lY), newUDim2(rx, rX, ry, rY))
        end,

        -- The raw state rather than the object, so that no array is copied to be read once.
        readQuery = function(value, typeName)
            return stateOf(value, typeName)
        end,

        newRaycastResult = function(instance, position, normal, material, distance)
            return newObject(RaycastResultKind, {
                Instance = instance, Position = position, Normal = normal,
                Material = material, Distance = distance,
            })
        end,
    }
end

function Prelude.install(env)
    env.Vector3 = Vector3
    env.Vector2 = Vector2
    env.CFrame = CFrame
    env.Color3 = Color3
    env.UDim = UDim
    env.UDim2 = UDim2
    env.Path2DControlPoint = Path2DControlPoint
    env.Ray = Ray
    env.Region3 = Region3
    env.Rect = Rect
    env.Vector3int16 = Vector3int16
    env.Axes = Axes
    env.Faces = Faces
    env.Font = Font
    env.PhysicalProperties = PhysicalProperties
    env.TweenInfo = TweenInfo
    env.NumberRange = NumberRange
    env.NumberSequence = NumberSequence
    env.NumberSequenceKeypoint = NumberSequenceKeypoint
    env.ColorSequence = ColorSequence
    env.ColorSequenceKeypoint = ColorSequenceKeypoint
    env.Random = Random
    env.RaycastParams = RaycastParams
    env.OverlapParams = OverlapParams
    env.CatalogSearchParams = CatalogSearchParams
    env.FloatCurveKey = FloatCurveKey
    env.RotationCurveKey = RotationCurveKey
    env.ValueCurveKey = ValueCurveKey
    env.SharedTable = SharedTable
    env.InstanceHandle = InstanceHandle
    env.SecurityCapabilities = SecurityCapabilities
    env.Content = Content
    env.User = User
    env.PathWaypoint = PathWaypoint
    env.DockWidgetPluginGuiInfo = DockWidgetPluginGuiInfo
    env.Vector2int16 = Vector2int16
    env.Region3int16 = Region3int16
    env.DateTime = DateTime

    env.BrickColor = BrickColor

    -- Vector3's metatable is the vector type's, outside the opaque loop above. env is the
    -- globals, so the tables are named rather than found by walking it.
    wrapEngineFunctions(Vector3Meta)
    for _, exported in {
        Vector3, Vector2, CFrame, Color3, UDim, UDim2, Path2DControlPoint, Ray, Region3, Rect,
        Vector3int16, Axes, Faces, Font, PhysicalProperties, TweenInfo, NumberRange,
        NumberSequence, NumberSequenceKeypoint, ColorSequence, ColorSequenceKeypoint, Random,
        RaycastParams, OverlapParams, CatalogSearchParams, FloatCurveKey, RotationCurveKey,
        ValueCurveKey, SharedTable, InstanceHandle, SecurityCapabilities, Content, User,
        PathWaypoint, DockWidgetPluginGuiInfo, Vector2int16, Region3int16, DateTime, BrickColor,
    } do
        wrapEngineFunctions(exported)
    end

    return env
end

return Prelude
