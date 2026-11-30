-- Standard hardware bitvector types (Bv<N>, SInt<N>) and hermetic bit.* intrinsics (CAMEO-HL-002 / CAMEO-HL-003)

global record BitVec
    userdata
    width: integer
    signed: boolean
    toInt: function(self): integer
    toHex: function(self): string
    popcnt: function(self): integer
    bits: function(self, integer, integer): BitVec
    zext: function(self, integer): BitVec
    sext: function(self, integer): BitVec
    asSigned: function(self): BitVec
    asUnsigned: function(self): BitVec
end

global record bit
    bv: function(integer, integer | string | BitVec): BitVec
    sint: function(integer, integer | string | BitVec): BitVec
    bits: function(integer | BitVec, integer, integer): integer | BitVec
    concat: function(...: BitVec): BitVec
    rep: function(integer, BitVec): BitVec
    zext: function(integer | BitVec, integer): BitVec
    sext: function(integer | BitVec, integer): BitVec
    popcnt: function(integer | BitVec): integer
    ashr: function(integer | BitVec, integer): integer | BitVec
    clz: function(integer | BitVec): integer
    ctz: function(integer | BitVec): integer
    rotl: function(integer | BitVec, integer): integer | BitVec
    rotr: function(integer | BitVec, integer): integer | BitVec
    bswap: function(integer | BitVec): integer | BitVec
    reverse: function(integer | BitVec): integer | BitVec
end
