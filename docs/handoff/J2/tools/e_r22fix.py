R = [
("kDiff addr intelAper >= 0L && kDiff addr intelAper < intelAperBytes then",
 "kDiff addr intelAper >= 0L<bytes> && kDiff addr intelAper < intelAperBytes * 1L<bytes> then"),
("int ((kDiff e a + 63L) / 64L)", "int ((kDiff e a + 63L<bytes>) / 64L<bytes>)"),
]
