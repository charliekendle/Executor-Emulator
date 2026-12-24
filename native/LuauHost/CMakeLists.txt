cmake_minimum_required(VERSION 3.20)
project(LuauHost LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Tag of the Luau checkout in ../luau. Keep in sync with build-native.ps1.
set(LUAUHOST_LUAU_VERSION "0.751" CACHE STRING "Luau version being built against")

# Build only the VM and compiler; the CLI, tests and analysis tools are not needed
# and roughly triple the build time.
set(LUAU_BUILD_CLI OFF CACHE BOOL "" FORCE)
set(LUAU_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(LUAU_BUILD_WEB OFF CACHE BOOL "" FORCE)
set(LUAU_EXTERN_C OFF CACHE BOOL "" FORCE)

add_subdirectory(${CMAKE_CURRENT_SOURCE_DIR}/../luau ${CMAKE_CURRENT_BINARY_DIR}/luau EXCLUDE_FROM_ALL)

add_library(LuauHost SHARED src/luauhost.cpp src/luauhook.cpp)

target_include_directories(LuauHost PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)

# luauhook.cpp needs Luau's internal object layout (Closure, the GC barriers) to replace
# a function's body in place. These are private headers of Luau.VM, not public API.
target_include_directories(LuauHost PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/../luau/VM/src
    ${CMAKE_CURRENT_SOURCE_DIR}/../luau/Common/include
)

target_compile_definitions(LuauHost PRIVATE
    LUAUHOST_BUILD=1
    LUAUHOST_LUAU_VERSION="${LUAUHOST_LUAU_VERSION}"
    _CRT_SECURE_NO_WARNINGS=1
)

target_link_libraries(LuauHost PRIVATE Luau.VM Luau.Compiler Luau.Ast Luau.Common)

set_target_properties(LuauHost PROPERTIES
    OUTPUT_NAME "LuauHost"
    RUNTIME_OUTPUT_DIRECTORY         "${CMAKE_BINARY_DIR}/bin"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/bin"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG   "${CMAKE_BINARY_DIR}/bin"
)

if(MSVC)
    target_compile_options(LuauHost PRIVATE /W3)
endif()
