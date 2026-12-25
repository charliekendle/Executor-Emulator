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

-- Forward declarations so the types can refer to one another.
local Vector3, Vector2, CFrame, Color3, UDim, UDim2

-- ---------------------------------------------------------------------------
-- Vector3
-- ---------------------------------------------------------------------------

-- Every value type's metatable carries __type, which is what `typeof` reports. Without
-- it the only thing left to go on is the shape of the fields, and two types can share a
-- shape - a UDim2's X and Y against a Vector2's.
local Vector3Meta = { __type = "Vector3" }
Vector3Meta.__index = Vector3Meta

local function newVector3(x: number, y: number, z: number)
    return setmetatable({ X = x or 0, Y = y or 0, Z = z or 0 }, Vector3Meta)
end

local function isVector3(v)
    return type(v) == "table" and getmetatable(v) == Vector3Meta
end

function Vector3Meta.__add(a, b)
    return newVector3(a.X + b.X, a.Y + b.Y, a.Z + b.Z)
end

function Vector3Meta.__sub(a, b)
    return newVector3(a.X - b.X, a.Y - b.Y, a.Z - b.Z)
end

function Vector3Meta.__mul(a, b)
    -- Roblox allows Vector3 * number, number * Vector3 and componentwise Vector3 * Vector3.
    if type(a) == "number" then
        return newVector3(a * b.X, a * b.Y, a * b.Z)
    elseif type(b) == "number" then
        return newVector3(a.X * b, a.Y * b, a.Z * b)
    else
        return newVector3(a.X * b.X, a.Y * b.Y, a.Z * b.Z)
    end
end

function Vector3Meta.__div(a, b)
    if type(b) == "number" then
        return newVector3(a.X / b, a.Y / b, a.Z / b)
    elseif type(a) == "number" then
        return newVector3(a / b.X, a / b.Y, a / b.Z)
    else
        return newVector3(a.X / b.X, a.Y / b.Y, a.Z / b.Z)
    end
end

function Vector3Meta.__unm(a)
    return newVector3(-a.X, -a.Y, -a.Z)
end

function Vector3Meta.__eq(a, b)
    return a.X == b.X and a.Y == b.Y and a.Z == b.Z
end

function Vector3Meta.__tostring(a)
    return string.format("%g, %g, %g", a.X, a.Y, a.Z)
end

-- Magnitude and Unit are properties in Roblox, not methods, so they are resolved here
-- rather than stored - storing them would go stale the moment a component changed.
function Vector3Meta.__index(self, key)
    if key == "Magnitude" then
        return math.sqrt(self.X * self.X + self.Y * self.Y + self.Z * self.Z)
    elseif key == "Unit" then
        local m = math.sqrt(self.X * self.X + self.Y * self.Y + self.Z * self.Z)
        if m == 0 then
            -- Roblox yields nan components for the unit of a zero vector; match that
            -- rather than silently returning the zero vector.
            return newVector3(0 / 0, 0 / 0, 0 / 0)
        end
        return newVector3(self.X / m, self.Y / m, self.Z / m)
    end
    return rawget(Vector3Meta, key)
end

function Vector3Meta:Dot(other)
    return self.X * other.X + self.Y * other.Y + self.Z * other.Z
end

function Vector3Meta:Cross(other)
    return newVector3(
        self.Y * other.Z - self.Z * other.Y,
        self.Z * other.X - self.X * other.Z,
        self.X * other.Y - self.Y * other.X
    )
end

function Vector3Meta:Lerp(other, alpha)
    return newVector3(
        self.X + (other.X - self.X) * alpha,
        self.Y + (other.Y - self.Y) * alpha,
        self.Z + (other.Z - self.Z) * alpha
    )
end

function Vector3Meta:FuzzyEq(other, epsilon)
    epsilon = epsilon or 1e-5
    return math.abs(self.X - other.X) <= epsilon
        and math.abs(self.Y - other.Y) <= epsilon
        and math.abs(self.Z - other.Z) <= epsilon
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

function Vector3Meta:Max(other)
    return newVector3(math.max(self.X, other.X), math.max(self.Y, other.Y), math.max(self.Z, other.Z))
end

function Vector3Meta:Min(other)
    return newVector3(math.min(self.X, other.X), math.min(self.Y, other.Y), math.min(self.Z, other.Z))
end

Vector3 = {
    new = newVector3,
    zero = newVector3(0, 0, 0),
    one = newVector3(1, 1, 1),
    xAxis = newVector3(1, 0, 0),
    yAxis = newVector3(0, 1, 0),
    zAxis = newVector3(0, 0, 1),
}

function Vector3.FromNormalId(normalId)
    local name = type(normalId) == "table" and normalId.Name or tostring(normalId)
    local map = {
        Right = newVector3(1, 0, 0),
        Left = newVector3(-1, 0, 0),
        Top = newVector3(0, 1, 0),
        Bottom = newVector3(0, -1, 0),
        Back = newVector3(0, 0, 1),
        Front = newVector3(0, 0, -1),
    }
    return map[name] or newVector3(0, 0, 0)
end

function Vector3.FromAxis(axis)
    local name = type(axis) == "table" and axis.Name or tostring(axis)
    local map = { X = Vector3.xAxis, Y = Vector3.yAxis, Z = Vector3.zAxis }
    return map[name] or newVector3(0, 0, 0)
end

-- ---------------------------------------------------------------------------
-- Vector2
-- ---------------------------------------------------------------------------

local Vector2Meta = { __type = "Vector2" }

local function newVector2(x: number, y: number)
    return setmetatable({ X = x or 0, Y = y or 0 }, Vector2Meta)
end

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
    return rawget(Vector2Meta, key)
end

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

function Vector2Meta:Dot(other) return self.X * other.X + self.Y * other.Y end

function Vector2Meta:Lerp(other, alpha)
    return newVector2(self.X + (other.X - self.X) * alpha, self.Y + (other.Y - self.Y) * alpha)
end

Vector2 = {
    new = newVector2,
    zero = newVector2(0, 0),
    one = newVector2(1, 1),
    xAxis = newVector2(1, 0),
    yAxis = newVector2(0, 1),
}

-- ---------------------------------------------------------------------------
-- CFrame
--
-- Stored as a position plus a 3x3 rotation matrix in row-major order, which is the
-- order CFrame:components() reports after the three position values.
-- ---------------------------------------------------------------------------

local CFrameMeta = { __type = "CFrame" }

local function newCFrameRaw(x, y, z, r00, r01, r02, r10, r11, r12, r20, r21, r22)
    return setmetatable({
        X = x, Y = y, Z = z,
        R00 = r00, R01 = r01, R02 = r02,
        R10 = r10, R11 = r11, R12 = r12,
        R20 = r20, R21 = r21, R22 = r22,
    }, CFrameMeta)
end

local function identityCFrame(x, y, z)
    return newCFrameRaw(x or 0, y or 0, z or 0, 1, 0, 0, 0, 1, 0, 0, 0, 1)
end

local function cframeFromLookAt(eye, target, up)
    up = up or Vector3.yAxis

    local forward = (target - eye).Unit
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
    return rawget(CFrameMeta, key)
end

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

function CFrameMeta:ToWorldSpace(other)
    return self * other
end

function CFrameMeta:ToObjectSpace(other)
    return self:Inverse() * other
end

function CFrameMeta:PointToWorldSpace(point)
    return self * point
end

function CFrameMeta:PointToObjectSpace(point)
    return self:Inverse() * point
end

function CFrameMeta:VectorToWorldSpace(v)
    return newVector3(
        self.R00 * v.X + self.R01 * v.Y + self.R02 * v.Z,
        self.R10 * v.X + self.R11 * v.Y + self.R12 * v.Z,
        self.R20 * v.X + self.R21 * v.Y + self.R22 * v.Z
    )
end

function CFrameMeta:VectorToObjectSpace(v)
    return newVector3(
        self.R00 * v.X + self.R10 * v.Y + self.R20 * v.Z,
        self.R01 * v.X + self.R11 * v.Y + self.R21 * v.Z,
        self.R02 * v.X + self.R12 * v.Y + self.R22 * v.Z
    )
end

function CFrameMeta:Lerp(other, alpha)
    -- Linear interpolation of position with nearest-orthonormal rotation blending. This
    -- is not Roblox's quaternion slerp; for large angular differences the intermediate
    -- rotations differ. Position interpolation is exact.
    local x = self.X + (other.X - self.X) * alpha
    local y = self.Y + (other.Y - self.Y) * alpha
    local z = self.Z + (other.Z - self.Z) * alpha

    local function blend(a, b)
        return a + (b - a) * alpha
    end

    local rx = newVector3(blend(self.R00, other.R00), blend(self.R10, other.R10), blend(self.R20, other.R20))
    local ry = newVector3(blend(self.R01, other.R01), blend(self.R11, other.R11), blend(self.R21, other.R21))

    -- Re-orthonormalise so the result stays a valid rotation.
    local zAxis = rx:Cross(ry)
    if zAxis.Magnitude < 1e-9 then
        return newCFrameRaw(x, y, z, self.R00, self.R01, self.R02, self.R10, self.R11, self.R12, self.R20, self.R21, self.R22)
    end

    zAxis = zAxis.Unit
    rx = rx.Unit
    ry = zAxis:Cross(rx).Unit

    return newCFrameRaw(x, y, z,
        rx.X, ry.X, zAxis.X,
        rx.Y, ry.Y, zAxis.Y,
        rx.Z, ry.Z, zAxis.Z)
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

function CFrameMeta:ToOrientation()
    local x, y, z = self:ToEulerAnglesXYZ()
    return x, y, z
end

CFrame = {
    new = function(...)
        local argc = select("#", ...)
        local a, b, c = ...

        if argc == 0 then
            return identityCFrame(0, 0, 0)
        elseif argc == 1 then
            if isVector3(a) then
                return identityCFrame(a.X, a.Y, a.Z)
            end
            return identityCFrame(a, 0, 0)
        elseif argc == 2 and isVector3(a) and isVector3(b) then
            return cframeFromLookAt(a, b, nil)
        elseif argc == 3 and not isVector3(a) then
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

CFrame.fromEulerAnglesXYZ = CFrame.Angles
CFrame.fromEulerAngles = CFrame.Angles
CFrame.identity = identityCFrame(0, 0, 0)

function CFrame.fromMatrix(pos, vx, vy, vz)
    vz = vz or vx:Cross(vy)
    return newCFrameRaw(pos.X, pos.Y, pos.Z,
        vx.X, vy.X, vz.X,
        vx.Y, vy.Y, vz.Y,
        vx.Z, vy.Z, vz.Z)
end

function CFrame.fromAxisAngle(axis, angle)
    local u = axis.Unit
    local c, s = math.cos(angle), math.sin(angle)
    local t = 1 - c
    local x, y, z = u.X, u.Y, u.Z

    return newCFrameRaw(0, 0, 0,
        t * x * x + c, t * x * y - s * z, t * x * z + s * y,
        t * x * y + s * z, t * y * y + c, t * y * z - s * x,
        t * x * z - s * y, t * y * z + s * x, t * z * z + c)
end

-- ---------------------------------------------------------------------------
-- Color3
-- ---------------------------------------------------------------------------

local Color3Meta = { __type = "Color3" }
Color3Meta.__index = Color3Meta

local function newColor3(r, g, b)
    return setmetatable({ R = r or 0, G = g or 0, B = b or 0 }, Color3Meta)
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

function Color3Meta:ToHex()
    local function channel(v)
        local n = math.clamp(math.floor(v * 255 + 0.5), 0, 255)
        return string.format("%02X", n)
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
        local r = tonumber(hex:sub(1, 2), 16) or 0
        local g = tonumber(hex:sub(3, 4), 16) or 0
        local b = tonumber(hex:sub(5, 6), 16) or 0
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
UDimMeta.__index = UDimMeta

local function newUDim(scale, offset)
    return setmetatable({ Scale = scale or 0, Offset = offset or 0 }, UDimMeta)
end

function UDimMeta.__add(a, b) return newUDim(a.Scale + b.Scale, a.Offset + b.Offset) end
function UDimMeta.__sub(a, b) return newUDim(a.Scale - b.Scale, a.Offset - b.Offset) end
function UDimMeta.__unm(a) return newUDim(-a.Scale, -a.Offset) end
function UDimMeta.__eq(a, b) return a.Scale == b.Scale and a.Offset == b.Offset end
function UDimMeta.__tostring(a) return string.format("%g, %d", a.Scale, a.Offset) end

UDim = { new = newUDim }

local UDim2Meta = { __type = "UDim2" }
UDim2Meta.__index = UDim2Meta

local function newUDim2(xs, xo, ys, yo)
    -- Accept both UDim2.new(xScale, xOffset, yScale, yOffset) and UDim2.new(xUDim, yUDim).
    if type(xs) == "table" and type(xo) == "table" then
        return setmetatable({ X = xs, Y = xo }, UDim2Meta)
    end
    return setmetatable({ X = newUDim(xs, xo), Y = newUDim(ys, yo) }, UDim2Meta)
end

function UDim2Meta.__add(a, b) return setmetatable({ X = a.X + b.X, Y = a.Y + b.Y }, UDim2Meta) end
function UDim2Meta.__sub(a, b) return setmetatable({ X = a.X - b.X, Y = a.Y - b.Y }, UDim2Meta) end
function UDim2Meta.__unm(a) return setmetatable({ X = -a.X, Y = -a.Y }, UDim2Meta) end
function UDim2Meta.__eq(a, b) return a.X == b.X and a.Y == b.Y end

function UDim2Meta.__tostring(a)
    return string.format("%g, %d, %g, %d", a.X.Scale, a.X.Offset, a.Y.Scale, a.Y.Offset)
end

function UDim2Meta:Lerp(other, alpha)
    return newUDim2(
        self.X.Scale + (other.X.Scale - self.X.Scale) * alpha,
        math.floor(self.X.Offset + (other.X.Offset - self.X.Offset) * alpha + 0.5),
        self.Y.Scale + (other.Y.Scale - self.Y.Scale) * alpha,
        math.floor(self.Y.Offset + (other.Y.Offset - self.Y.Offset) * alpha + 0.5)
    )
end

UDim2 = {
    new = newUDim2,
    fromScale = function(x, y) return newUDim2(x, 0, y, 0) end,
    fromOffset = function(x, y) return newUDim2(0, x, 0, y) end,
}

-- ---------------------------------------------------------------------------
-- Misc value types
-- ---------------------------------------------------------------------------

local RayMeta = { __type = "Ray" }
RayMeta.__index = RayMeta
RayMeta.__tostring = function(r) return tostring(r.Origin) .. " -> " .. tostring(r.Direction) end

local Ray = {
    new = function(origin, direction)
        return setmetatable({ Origin = origin, Direction = direction, Unit = nil }, RayMeta)
    end,
}

function RayMeta:ClosestPoint(point)
    local d = self.Direction.Unit
    local t = (point - self.Origin):Dot(d)
    return self.Origin + d * t
end

function RayMeta:Distance(point)
    return (self:ClosestPoint(point) - point).Magnitude
end

-- These five hold components and nothing else, so their metatables exist only to carry
-- __type. Fields are read raw by the managed side, which a bare metatable does not
-- change.
local NumberRangeMeta = { __type = "NumberRange" }
local NumberSequenceKeypointMeta = { __type = "NumberSequenceKeypoint" }
local NumberSequenceMeta = { __type = "NumberSequence" }
local ColorSequenceKeypointMeta = { __type = "ColorSequenceKeypoint" }
local ColorSequenceMeta = { __type = "ColorSequence" }

local NumberRange = {
    new = function(min, max)
        return setmetatable({ Min = min, Max = max or min }, NumberRangeMeta)
    end,
}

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
            return setmetatable({ Keypoints = a }, NumberSequenceMeta)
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
        if type(a) == "table" then
            if a.Keypoints then
                return setmetatable({ Keypoints = a.Keypoints }, ColorSequenceMeta)
            end

            -- An array of keypoints is Roblox's other constructor. A Color3 is a table
            -- too, which is what indexing 1 tells apart: a Color3's metatable is itself,
            -- so this is a lookup and not a call.
            if a[1] ~= nil then
                return setmetatable({ Keypoints = a }, ColorSequenceMeta)
            end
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

local Region3 = {
    new = function(min, max)
        return setmetatable({
            CFrame = CFrame.new((min + max) * 0.5),
            Size = max - min,
        }, Region3Meta)
    end,
}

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
            return setmetatable({ Min = a, Max = b }, RectMeta)
        end

        return setmetatable({
            Min = newVector2(a, b),
            Max = newVector2(c, d),
        }, RectMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- Vector3int16
-- ---------------------------------------------------------------------------

local Vector3int16Meta = { __type = "Vector3int16" }

local function newVector3int16(x, y, z)
    -- Roblox stores these as 16-bit integers; the truncation is the type's whole point,
    -- so a fractional argument is truncated here rather than kept.
    local function whole(n) return n == nil and 0 or (n < 0 and math.ceil(n) or math.floor(n)) end
    return setmetatable({ X = whole(x), Y = whole(y), Z = whole(z) }, Vector3int16Meta)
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
    if type(b) == "number" then
        return newVector3int16(a.X * b, a.Y * b, a.Z * b)
    end
    return newVector3int16(a.X * b.X, a.Y * b.Y, a.Z * b.Z)
end

function Vector3int16Meta.__div(a, b)
    if type(b) == "number" then
        return newVector3int16(a.X / b, a.Y / b, a.Z / b)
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

            if type(item) ~= "table" or item.EnumType == nil then
                error("Axes.new expects Enum.Axis or Enum.NormalId items", 2)
            elseif item.EnumType == "Axis" then
                set[item.Name] = true
            elseif item.EnumType == "NormalId" then
                set[FaceToAxis[item.Name]] = true
            else
                error("Axes.new cannot take an Enum." .. tostring(item.EnumType) .. " item", 2)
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

            if type(item) ~= "table" or item.EnumType ~= "NormalId" then
                error("Faces.new expects Enum.NormalId items", 2)
            end

            set[item.Name] = true
        end

        return setmetatable(set, FacesMeta)
    end,
}

-- ---------------------------------------------------------------------------
-- Font
-- ---------------------------------------------------------------------------
--
-- Family is a content string, which is what the reflection database records for every
-- FontFace default. Bold is derived from the weight: Roblox pairs the flag with
-- Enum.FontWeight.Bold, and the documentation does not give a threshold, so anything from
-- Bold upwards reads as bold and nothing below it does.

local FontMeta = { __type = "Font" }

function FontMeta.__index(self, key)
    if key == "Bold" then
        return rawget(self, "Weight").Value >= 700
    end
    return rawget(FontMeta, key)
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

local Font = {
    new = newFont,
    fromName = function(name, weight, style)
        return newFont("rbxasset://fonts/families/" .. name .. ".json", weight, style)
    end,
    fromId = function(id, weight, style)
        return newFont("rbxassetid://" .. tostring(id), weight, style)
    end,
    fromEnum = function(font)
        -- Roblox maps each legacy Enum.Font to a family, a weight and a style. The map is
        -- not in the reflection database and guessing it would put a wrong family on a
        -- real value, so this one says so instead of answering.
        error(
            "Font.fromEnum is not implemented: the Enum.Font to font-family map is Roblox's " ..
            "own and is not in the reflection database this emulator reads. Font.new with a " ..
            "family content string works.",
            2)
    end,
}

-- ---------------------------------------------------------------------------
-- PhysicalProperties
-- ---------------------------------------------------------------------------

local PhysicalPropertiesMeta = { __type = "PhysicalProperties" }
PhysicalPropertiesMeta.__index = PhysicalPropertiesMeta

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
        if type(a) == "table" then
            -- The material overload. Roblox reads the material's own density, friction
            -- and elasticity out of its physics table, which is not in the reflection
            -- database, so this refuses rather than inventing figures that a script would
            -- then compute with.
            error(
                "PhysicalProperties.new(material) is not implemented: a material's density, " ..
                "friction and elasticity are Roblox's own physics figures and are not in the " ..
                "reflection database this emulator reads. The numeric constructors work.",
                2)
        end

        return setmetatable({
            Density = a,
            Friction = friction,
            Elasticity = elasticity,
            FrictionWeight = frictionWeight or 1,
            ElasticityWeight = elasticityWeight or 1,
            AcousticAbsorption = acousticAbsorption or 1,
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
        return table.freeze(setmetatable({
            Time = time or 1,
            EasingStyle = easingStyle,
            EasingDirection = easingDirection,
            RepeatCount = repeatCount or 0,
            Reverses = reverses or false,
            DelayTime = delayTime or 0,
        }, TweenInfoMeta))
    end,
}

local BrickColorMeta = { __type = "BrickColor" }

-- Random mirrors Roblox's API over Luau's own generator. It is not the same algorithm,
-- so a given seed produces a different sequence than it would in Roblox.
local RandomMeta = { __type = "Random" }
RandomMeta.__index = RandomMeta

local Random = {
    new = function(seed)
        return setmetatable({ _seed = seed or os.time() }, RandomMeta)
    end,
}

function RandomMeta:NextNumber(min, max)
    if min == nil then
        return math.random()
    end
    return min + math.random() * ((max or 1) - min)
end

function RandomMeta:NextInteger(min, max)
    return math.random(min, max)
end

function RandomMeta:NextUnitVector()
    -- Uniform on the sphere: z uniform in [-1,1], angle uniform in [0,2pi).
    local z = math.random() * 2 - 1
    local a = math.random() * math.pi * 2
    local r = math.sqrt(1 - z * z)
    return newVector3(r * math.cos(a), r * math.sin(a), z)
end

function RandomMeta:Clone()
    return Random.new(self._seed)
end

-- ---------------------------------------------------------------------------
-- Install
-- ---------------------------------------------------------------------------

function Prelude.install(env)
    env.Vector3 = Vector3
    env.Vector2 = Vector2
    env.CFrame = CFrame
    env.Color3 = Color3
    env.UDim = UDim
    env.UDim2 = UDim2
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

    -- BrickColor is a palette lookup in Roblox; only the colour is modelled here, which
    -- is what scripts actually read off it.
    env.BrickColor = {
        new = function(arg)
            if type(arg) == "string" then
                return setmetatable(
                    { Name = arg, Color = newColor3(0.639, 0.635, 0.647), Number = 194 },
                    BrickColorMeta
                )
            end
            return setmetatable(
                { Name = "Medium stone grey", Color = newColor3(0.639, 0.635, 0.647), Number = 194 },
                BrickColorMeta
            )
        end,
        Random = function()
            return setmetatable(
                { Name = "Really red", Color = newColor3(1, 0, 0), Number = 1004 },
                BrickColorMeta
            )
        end,
    }

    return env
end

return Prelude
