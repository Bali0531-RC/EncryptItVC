# Protocol v2

## Control channel (TCP + TLS)
Frames: 4-byte big-endian length + UTF-8 JSON (max 64 KB). Envelope: `Type`, `From`, `To`, `Channel`, `Content`, `Timestamp`, `Data{}`.
Types: LOGIN, REGISTER, CREATE_CHANNEL, DELETE_CHANNEL, JOIN_CHANNEL, LEAVE_CHANNEL, CHAT_MESSAGE, GET_CHANNELS / CHANNELS_LIST, GET_USERS / USERS_LIST, GRANT_PERMISSION / PERMISSION_GRANTED, UPDATE_VOICE_STATUS, USER_JOINED / USER_LEFT, PING / PONG, ERROR (`fatal` ends the session).
`LOGIN_SUCCESS` carries the voice session (id, UDP port, 32-byte master key).

## Voice (UDP)
Packet: `[type:1][sessionId:4][counter:8][ciphertext][tag:16]`; header is AAD, counter is the nonce (strictly increasing; replays dropped). Keys: HKDF-SHA256 from the master key, one per direction. Ciphertext is never empty (a 1-byte pad is used for HELLO). Client→server plaintext = Opus frame (48 kHz mono, 20 ms); server→client = senderId(u32) + seq(u32) + Opus. The client sends HELLO every 5 s so the server learns its (NAT-mapped) endpoint from authenticated packets.
